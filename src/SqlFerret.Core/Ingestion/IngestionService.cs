// src/SqlFerret.Core/Ingestion/IngestionService.cs
using System.Collections.Concurrent;
using SqlFerret.Core.Filtering;
using SqlFerret.Core.Model;
using SqlFerret.Core.Normalization;
using SqlFerret.Core.Parameters;
using SqlFerret.Core.Storage;

namespace SqlFerret.Core.Ingestion;

public class IngestionService(DuckDbProject project, IngestionOptions options)
{
    private readonly RedactionPolicy _redaction = new(options.Redaction);
    private readonly Func<ExecutionEvent, bool> _ingestKeep = FilterCompiler.ToIngestPredicate(options.Filters);

    /// <summary>
    /// Le texte d'instruction n'est conservé verbatim que si les <b>deux</b> politiques
    /// l'autorisent. Gouverne les trois colonnes qui portent un input buffer en clair :
    /// <c>blocking_processes.inputbuf</c>, <c>blocking_reports.raw_xml</c> et
    /// <c>deadlock_reports.graph_xml</c>. Les deux XML ne sont pas sanitisables sans réécrire
    /// chaque nœud <c>inputbuf</c> du document ; tant que ce n'est pas fait, <c>literals</c> ne
    /// peut que refuser de les conserver — les garder contredirait la politique demandée depuis
    /// une colonne voisine.
    /// </summary>
    private bool VerbatimStatementTextAllowed =>
        options.Redaction == RedactionMode.Off && options.SqlText == SqlTextSanitization.Raw;


    public IngestionResult Ingest(string sourcePath,
        IEnumerable<(IXeEventData ev, string fileName, long offset)> events,
        int filesCount = 1, long bytesTotal = 0,
        IProgress<IngestionProgress>? progress = null)
    {
        long runId = project.BeginRun(sourcePath, filesCount, bytesTotal,
            redactionPolicy: options.Redaction.ToString().ToLowerInvariant(),
            sqlText: options.SqlText);

        long read = 0, mapped = 0, unmapped = 0, cleaned = 0, tokenizeFailures = 0;
        long sqlTextSanitizeFailures = 0;
        long serverDiagnostics = 0, serverDiagnosticsUnhandled = 0, serverDiagnosticsParseFailures = 0;
        long embeddedBlocking = 0, embeddedBlockingFailures = 0;
        var diagSamples = new List<ServerDiagnosticsSample>();   // reaffecte a la vidange
        long blocking = 0, deadlocks = 0, blockingParseFailures = 0;
        long planProfiles = 0, planParseFailures = 0, planWriteFailures = 0;
        var planWriter = new SqlFerret.Core.Plans.PlanArtifactWriter(options.PlanProfileDir);
        var planBuffer = new List<PreparedPlanProfile>(options.BatchSize);
        var planThresholds = new SqlFerret.Core.Plans.PlanFindingThresholds();
        string currentFile = "";
        var buffer = new List<PreparedRow>(options.BatchSize);
        // Statements wait here until a batch is full, then are normalized in parallel and
        // written in arrival order. Normalization was the ingest thread's main cost: two full
        // ScriptDom parses per event, on one core out of all those available.
        var pending = new List<ExecutionEvent>(options.BatchSize);
        int parallelism = options.NormalizeParallelism > 0 ? options.NormalizeParallelism : Environment.ProcessorCount;
        var cache = new ConcurrentDictionary<string, NormalizedQuery>(StringComparer.Ordinal);

        // Rapports de blocage en attente, des deux sources, dans l'ordre d'arrivee. Une transaction
        // par rapport ecrivait 67 rapports par seconde.
        var blockingBuffer = new List<PreparedBlockingReport>();

        void FlushBlocking()
        {
            project.InsertBlockingBatch(runId, blockingBuffer);
            blockingBuffer.Clear();
        }

        void AddBlocking(PreparedBlockingReport report)
        {
            blockingBuffer.Add(report);
            if (blockingBuffer.Count >= options.BatchSize) FlushBlocking();
        }

        var deadlockBuffer = new List<DeadlockReport>();

        void FlushDeadlocks()
        {
            project.InsertDeadlockBatch(runId, deadlockBuffer);
            deadlockBuffer.Clear();
        }

        void FlushStatements()
        {
            // Avant les instructions du lot : une signature vue des deux cotes garde ainsi les
            // dates qu'elle avait quand chaque rapport etait ecrit des son arrivee.
            FlushBlocking();
            var prepared = new (NormalizedQuery Nq, string Text, NormalizedQuery Safe, bool SanitizeFailed)[pending.Count];
            Parallel.For(0, pending.Count, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, i =>
            {
                var raw = pending[i].SqlTextRaw;
                var nq = NormalizeCached(raw, cache);
                // Sanitize before the row is built, so unredacted literals never reach storage.
                // safe carries the substituted NormalizedSql: on tokenize failure the normalizer's
                // fallback leaves literals intact, and normalized_queries lives in the same file.
                var (text, safe, failed) = SqlTextSanitizer.Apply(raw, nq, options.SqlText);
                prepared[i] = (nq, text, safe, failed);
            });

            for (int i = 0; i < pending.Count; i++)
            {
                var (nq, text, safe, sanitizeFailed) = prepared[i];
                if (nq.TokenizeFailed) tokenizeFailures++;
                if (sanitizeFailed) sqlTextSanitizeFailures++;
                buffer.Add(new PreparedRow(pending[i] with { SqlTextRaw = text }, safe, RedactParams(pending[i])));
            }
            pending.Clear();
            project.InsertBatch(runId, buffer);
            buffer.Clear();
        }
        // Plafond du tampon de diagnostics quand aucun cycle ne se ferme. Il suit la taille de
        // lot choisie par l'operateur : un cycle reel porte quatre a six echantillons, donc dix
        // lots sont trois ordres de grandeur au-dessus et ne peuvent pas couper une capture saine.
        int maxBufferedDiagnostics = options.BatchSize * 10;
        // Le plus tardif des echantillons de diagnostics vus, tampon courant compris.
        var maxDiagSampleAt = DateTime.MinValue;

        foreach (var (ev, fileName, offset) in events)
        {
            currentFile = fileName;
            read++;

            var bkind = EventMapper.ClassifyBlocking(ev.Name);
            if (bkind != BlockingEventKind.None)
            {
                if (bkind == BlockingEventKind.Blocked)
                {
                    var xml = EventMapper.ExtractBlockingXml(ev);
                    var rep = xml is null ? null : BlockingReportParser.Parse(xml, ev.Timestamp);
                    if (rep is null) { blockingParseFailures++; continue; }
                    // Le XML brut porte les input buffers en clair : meme porte que
                    // PrepareProc, donc meme condition.
                    var rawXml = VerbatimStatementTextAllowed ? xml : null;
                    AddBlocking(Prepare(rep, rawXml, cache));
                    blocking++;
                }
                else
                {
                    var xml = EventMapper.ExtractDeadlockXml(ev);
                    var dl = xml is null ? null : DeadlockReportParser.Parse(xml, ev.Timestamp);
                    if (dl is null) { blockingParseFailures++; continue; }
                    deadlockBuffer.Add(dl with { GraphXmlRedacted = VerbatimStatementTextAllowed ? dl.GraphXmlRedacted : "<redacted/>" });
                    if (deadlockBuffer.Count >= options.BatchSize) FlushDeadlocks();
                    deadlocks++;
                }
                continue;
            }

            if (EventMapper.IsPlanProfile(ev.Name))
            {
                var planXml = EventMapper.ExtractShowplanXml(ev);
                var profile = planXml is null
                    ? null
                    : SqlFerret.Core.Plans.PlanProfileParser.TryParse(planXml, ev, planThresholds);
                if (profile is null) { planParseFailures++; continue; }

                var outcome = planWriter.Write(profile, planXml!);
                if (outcome == SqlFerret.Core.Plans.PlanWriteOutcome.Failed) planWriteFailures++;
                planBuffer.Add(new PreparedPlanProfile(profile, outcome));
                planProfiles++;

                if (planBuffer.Count >= options.BatchSize)
                {
                    project.InsertPlanProfileBatch(runId, planBuffer);
                    planBuffer.Clear();
                }
                continue;
            }

            if (EventMapper.IsServerDiagnostics(ev.Name))
            {
                var (comp, state, data) = EventMapper.ExtractDiagnostics(ev);
                var sample = ServerDiagnosticsParser.TryParse(comp, state, data, ev.Timestamp);

                switch (sample.Outcome)
                {
                    case DiagnosticsOutcome.Parsed: serverDiagnostics++; break;
                    case DiagnosticsOutcome.Unhandled: serverDiagnosticsUnhandled++; break;
                    default: serverDiagnosticsParseFailures++; break;
                }
                // Un cycle ne peut s'etre ferme que si CET echantillon a ouvert un ecart. La
                // question se pose en O(1) ; Group() trie le tampon entier, et l'appeler sur
                // chaque evenement rendait l'ingestion quadratique.
                //
                // La comparaison porte sur le MAXIMUM vu et non sur le dernier ARRIVE, parce que
                // Group() tranche sur le tampon trie. Les deux disent la meme chose en arrivee
                // chronologique, et divergent des qu'une capture ordonne ses evenements a sa
                // guise : la vidange ecrivait alors un cycle comme clos alors qu'il lui restait
                // des echantillons a recevoir, et le stockait en fragments — ce que le
                // commentaire ci-dessous promet justement de ne jamais faire.
                bool boundaryJustOpened = diagSamples.Count > 0
                    && sample.CapturedAt - maxDiagSampleAt > HealthCycleGrouper.CycleGap;
                if (sample.CapturedAt > maxDiagSampleAt) maxDiagSampleAt = sample.CapturedAt;
                diagSamples.Add(sample);

                // Vidange par lots, mais jamais au milieu d'un cycle : les quatre composants d'un
                // cycle doivent etre groupes ensemble, et une coupure les repartirait sur deux
                // cycles. On attend donc que l'echantillon suivant soit eloigne du precedent —
                // meme seuil que HealthCycleGrouper — avant de vider.
                if (diagSamples.Count >= options.BatchSize
                    && (boundaryJustOpened || diagSamples.Count >= maxBufferedDiagnostics))
                {
                    var cycles = HealthCycleGrouper.Group(diagSamples);
                    if (cycles.Count > 1)
                    {
                        // Le dernier cycle peut encore recevoir des echantillons : on le garde.
                        project.InsertHealthCycles(runId, [.. cycles.Take(cycles.Count - 1)]);
                        diagSamples = [.. cycles[cycles.Count - 1].Samples];
                        maxDiagSampleAt = diagSamples[^1].CapturedAt;
                    }
                    else if (diagSamples.Count >= maxBufferedDiagnostics)
                    {
                        // Aucun cycle ne s'est ferme, et le tampon a franchi le plafond. Une
                        // capture dont les evenements arrivent en rafales sous la seconde n'en
                        // ferme jamais aucun : sans cette issue, rien n'etait ecrit, tout restait
                        // en memoire, et Group() retriait le tampon entier a chaque evenement.
                        // Un vrai cycle porte quatre a six echantillons ; au-dela du plafond ce
                        // n'est plus un cycle mais une pathologie, et « ne jamais couper un
                        // cycle » cesse de primer sur l'epuisement memoire de l'hote.
                        project.InsertHealthCycles(runId, cycles);
                        diagSamples = [];
                        maxDiagSampleAt = DateTime.MinValue;
                    }
                }

                // Les rapports de blocage integres passent par PrepareProc comme les autres :
                // meme porte de confidentialite, meme empreinte d'inputbuf, aucun code nouveau.
                // Ils sont comptes a part : un rapport integre est un fragment de CET evenement,
                // pas un blocked_process_report, et l'ajouter a `blocking` ferait depasser
                // events_read a la somme de reconciliation.
                foreach (var reportXml in sample.EmbeddedBlockingXml)
                {
                    var rep = BlockingReportParser.Parse(reportXml, ev.Timestamp);
                    if (rep is null) { embeddedBlockingFailures++; continue; }
                    // Meme porte que le chemin evenement : le fragment porte les input buffers
                    // en clair. Passer `null` en dur ici perdait le XML dans le seul mode dont
                    // l'objet est de tout conserver, et sans recours — les tables health ne
                    // gardent que des scalaires.
                    var embRaw = VerbatimStatementTextAllowed ? reportXml : null;
                    AddBlocking(Prepare(rep, embRaw, cache) with { Source = "diagnostics" });
                    embeddedBlocking++;
                }
                continue;
            }

            var e = EventMapper.Map(ev, fileName, offset);
            if (e.EventClass == EventClass.Unknown || string.IsNullOrEmpty(e.SqlTextRaw)) { unmapped++; continue; }
            if (!_ingestKeep(e)) { cleaned++; continue; }

            pending.Add(e);
            mapped++;

            if (pending.Count >= options.BatchSize)
            {
                FlushStatements();
                progress?.Report(new IngestionProgress(read, mapped, unmapped, cleaned, tokenizeFailures, currentFile));
            }
        }
        if (pending.Count > 0) FlushStatements();
        FlushBlocking();
        FlushDeadlocks();
        if (planBuffer.Count > 0) project.InsertPlanProfileBatch(runId, planBuffer);
        if (diagSamples.Count > 0)
            project.InsertHealthCycles(runId, HealthCycleGrouper.Group(diagSamples));

        progress?.Report(new IngestionProgress(read, mapped, unmapped, cleaned, tokenizeFailures, currentFile));
        project.FinishRun(runId, read, mapped, unmapped, cleaned, tokenizeFailures,
            blocking, deadlocks, blockingParseFailures, planProfiles, planParseFailures, planWriteFailures,
            sqlTextSanitizeFailures,
            serverDiagnostics, serverDiagnosticsUnhandled, serverDiagnosticsParseFailures,
            embeddedBlocking, embeddedBlockingFailures);
        return new IngestionResult(runId, read, mapped, unmapped, cleaned, tokenizeFailures,
            blocking, deadlocks, blockingParseFailures, planProfiles, planParseFailures, planWriteFailures,
            sqlTextSanitizeFailures,
            serverDiagnostics, serverDiagnosticsUnhandled, serverDiagnosticsParseFailures,
            embeddedBlocking, embeddedBlockingFailures);
    }

    /// <summary>Texts above this length are normalized every time: they are DDL and module
    /// bodies, rarely repeated, and caching them would hold the large ones in memory.</summary>
    private const int MaxCachedTextLength = 16 * 1024;

    /// <summary>Past this many distinct texts the cache starts over, which bounds its memory on
    /// a capture where nothing repeats.</summary>
    private const int MaxCachedTexts = 100_000;

    /// <summary>
    /// QueryNormalizer is a pure function of the text, so a text seen before is not parsed
    /// again: a service polling with the same statement every few seconds is normalized once.
    /// </summary>
    private static NormalizedQuery NormalizeCached(string raw, ConcurrentDictionary<string, NormalizedQuery> cache)
    {
        if (raw.Length > MaxCachedTextLength) return QueryNormalizer.Normalize(raw);
        if (cache.TryGetValue(raw, out var hit)) return hit;
        var nq = QueryNormalizer.Normalize(raw);
        if (cache.Count >= MaxCachedTexts) cache.Clear();
        cache.TryAdd(raw, nq);
        return nq;
    }

    private PreparedBlockingReport Prepare(BlockingReport rep, string? rawXml, ConcurrentDictionary<string, NormalizedQuery> cache)
    {
        return new PreparedBlockingReport(rep, PrepareProc(rep.Blocked, cache), PrepareProc(rep.Blocking, cache), rawXml);
    }

    private const string FallbackRedactedPlaceholder = "(unparseable inputbuf; redacted)";

    /// <summary>
    /// L'input buffer est du texte d'instruction : il relève de <c>--sanitize-sql-text</c> autant
    /// que de la rédaction. Les deux politiques se <b>composent</b> plutôt que de s'ignorer — le
    /// verbatim n'est conservé que si la rédaction est <c>off</c> <i>et</i> la politique de texte
    /// <c>raw</c>. Prises séparément, chacune laissait un trou : <c>--sanitize-sql-text literals</c>
    /// n'était pas consulté ici du tout, si bien qu'un import
    /// <c>--redaction off --sanitize-sql-text literals</c> écrivait l'input buffer littéral, à
    /// rebours de ce que la politique demandée annonçait.
    /// <para>Composer dans ce sens, et pas l'inverse, garantit que la sanitisation ne peut jamais
    /// relâcher ce que la rédaction retenait : le comportement par défaut ne bouge pas.</para>
    /// </summary>
    private PreparedBlockingProcess PrepareProc(BlockingProcess p, ConcurrentDictionary<string, NormalizedQuery> cache)
    {
        if (string.IsNullOrEmpty(p.InputBufRaw))
            return new PreparedBlockingProcess(p, null, null);
        var nq = NormalizeCached(p.InputBufRaw, cache);
        var keyed = p with { InputBufFingerprint = nq.NormalizedHash };

        if (VerbatimStatementTextAllowed)
        {
            // Les deux politiques autorisent le verbatim : stocker tel quel, sans masquage.
            return new PreparedBlockingProcess(keyed, nq, p.InputBufRaw);
        }
        if (nq.TokenizeFailed)
        {
            // FallbackCollapse a laissé les littéraux intacts. On remplace l'input buffer stocké
            // *et* le NormalizedSql par un substitut : les deux vivent dans le même fichier et se
            // rejoignent sur la même empreinte, corriger l'un seul déplacerait la fuite.
            // NormalizedHash, non réversible, est conservé pour les jointures d'empreinte.
            var failedNq = nq with { NormalizedSql = FallbackRedactedPlaceholder };
            return new PreparedBlockingProcess(keyed, failedNq, FallbackRedactedPlaceholder);
        }
        // Tokenisation réussie : ScriptDom a déjà retiré les littéraux. On stocke la variante
        // QI-collapsed et non NormalizedSql — sous SET QUOTED_IDENTIFIER OFF, "alice@example.com"
        // est une valeur que NormalizedSql laisserait passer. Voir NormalizedQuery.QiCollapsedSql.
        var safeNq = nq with { NormalizedSql = nq.QiCollapsedSql };
        return new PreparedBlockingProcess(keyed, safeNq, safeNq.NormalizedSql);
    }

    private List<PreparedParameter> RedactParams(ExecutionEvent e)
    {
        var list = new List<PreparedParameter>();
        foreach (var p in e.Parameters)
        {
            if (options.Redaction == RedactionMode.Off) continue; // off → no parameter rows
            var (stored, redacted) = _redaction.Apply(p.Name, p.ValueText);
            list.Add(new PreparedParameter(p.Ordinal, p.Name, p.SourceKind.ToString().ToLowerInvariant(),
                      p.SqlTypeGuess, stored, redacted, false, p.ParseConfidence));
        }
        return list;
    }
}
