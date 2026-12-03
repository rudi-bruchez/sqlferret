// src/SqlFerret.Core/Storage/DuckDbProject.cs
using DuckDB.NET.Data;
using SqlFerret.Core.Ingestion;
using SqlFerret.Core.Model;
using SqlFerret.Core.Normalization;

namespace SqlFerret.Core.Storage;

public sealed partial class DuckDbProject : IDisposable
{
    public DuckDBConnection Connection { get; }

    private long _nextExecutionId = -1;
    private long _nextRunId = -1;
    private long _nextHealthCycleId = -1;
    private long _nextHealthSampleId = -1;

    private DuckDbProject(DuckDBConnection conn) => Connection = conn;

    public static DuckDbProject Open(string path)
    {
        var conn = new DuckDBConnection($"Data Source={path}");
        conn.Open();
        CreateSchema(conn);
        return new DuckDbProject(conn);
    }

    /// <summary>
    /// Ouvre le projet en lecture seule. Le schéma n'est pas créé ni migré : la base doit exister.
    /// Destinée aux chemins d'analyse qui ne doivent en aucun cas modifier la pièce à conviction.
    /// </summary>
    public static DuckDbProject OpenReadOnly(string path)
    {
        var conn = new DuckDBConnection($"Data Source={path};ACCESS_MODE=READ_ONLY");
        conn.Open();
        return new DuckDbProject(conn);
    }

    private static void CreateSchema(DuckDBConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS ingestion_runs (
          run_id BIGINT PRIMARY KEY, source_path TEXT, files_count INTEGER, bytes_total BIGINT,
          started_at TIMESTAMP, finished_at TIMESTAMP, events_read BIGINT, events_mapped BIGINT,
          events_unmapped BIGINT, events_cleaned BIGINT, tokenize_failures BIGINT,
          events_blocking BIGINT, events_deadlocks BIGINT, blocking_parse_failures BIGINT,
          normalizer_version INTEGER, redaction_policy TEXT);

        CREATE TABLE IF NOT EXISTS executions (
          execution_id BIGINT PRIMARY KEY, run_id BIGINT, captured_at TIMESTAMP, event_name TEXT,
          event_class TEXT, object_name TEXT, is_system BOOLEAN, database_name TEXT, login_name TEXT,
          client_hostname TEXT, client_app_name TEXT, session_id INTEGER, duration_us BIGINT,
          cpu_time_us BIGINT, logical_reads BIGINT, physical_reads BIGINT, writes BIGINT, row_count BIGINT,
          query_hash TEXT, query_plan_hash TEXT, sql_text_raw TEXT, normalized_hash TEXT,
          xe_file_name TEXT, file_offset BIGINT);

        CREATE TABLE IF NOT EXISTS normalized_queries (
          normalized_hash TEXT PRIMARY KEY, normalized_sql TEXT, statement_kind TEXT,
          primary_table TEXT, target_object TEXT, normalizer_version INTEGER,
          first_seen_at TIMESTAMP, last_seen_at TIMESTAMP);

        CREATE TABLE IF NOT EXISTS execution_parameters (
          execution_id BIGINT, ordinal INTEGER, name TEXT, source_kind TEXT, sql_type_guess TEXT,
          value_text TEXT, value_redacted BOOLEAN, is_truncated BOOLEAN, parse_confidence DOUBLE);

        CREATE TABLE IF NOT EXISTS blocking_reports (
          report_id BIGINT PRIMARY KEY, run_id BIGINT, captured_at TIMESTAMP,
          monitor_loop INTEGER, database_id INTEGER, raw_xml TEXT);

        CREATE TABLE IF NOT EXISTS blocking_processes (
          report_id BIGINT, role TEXT, spid INTEGER, ecid INTEGER, status TEXT,
          wait_resource_raw TEXT, wait_resource_type TEXT, object_id BIGINT, hobt_id BIGINT,
          wait_time_us BIGINT, lock_mode TEXT, isolation_level TEXT, trancount INTEGER,
          client_app TEXT, host_name TEXT, login_name TEXT,
          inputbuf TEXT, inputbuf_fingerprint TEXT);

        CREATE TABLE IF NOT EXISTS deadlock_reports (
          report_id BIGINT PRIMARY KEY, run_id BIGINT, captured_at TIMESTAMP,
          victim_spids TEXT, participant_spids TEXT, graph_xml TEXT);

        CREATE TABLE IF NOT EXISTS health_cycles (
          cycle_id BIGINT PRIMARY KEY, run_id BIGINT, cycle_at TIMESTAMP, series_key TEXT);

        CREATE TABLE IF NOT EXISTS health_samples (
          sample_id BIGINT PRIMARY KEY, cycle_id BIGINT, run_id BIGINT, captured_at TIMESTAMP,
          component TEXT, state TEXT, handled BOOLEAN);

        CREATE TABLE IF NOT EXISTS health_metrics (
          sample_id BIGINT, name TEXT, value_num DOUBLE, value_big BIGINT, value_text TEXT);

        CREATE TABLE IF NOT EXISTS health_waits (
          sample_id BIGINT, preemptive BOOLEAN, ranking TEXT,
          wait_type TEXT, waits BIGINT, avg_wait_us BIGINT, max_wait_us BIGINT);

        CREATE TABLE IF NOT EXISTS health_cpu_requests (
          sample_id BIGINT, session_id INTEGER, request_id INTEGER, command TEXT,
          cpu_time_us BIGINT, cpu_utilization DOUBLE, task_address TEXT);

        CREATE TABLE IF NOT EXISTS health_pending_tasks (
          sample_id BIGINT, entry_point TEXT, task_count BIGINT);

        -- offset_bytes, pas offset : OFFSET est reserve en DuckDB et devrait etre quote partout.
        CREATE TABLE IF NOT EXISTS health_pending_io (
          sample_id BIGINT, duration_us BIGINT, file_path TEXT, handle TEXT, offset_bytes BIGINT);

        CREATE TABLE IF NOT EXISTS health_memory_entries (
          sample_id BIGINT, report_name TEXT, unit TEXT, description TEXT,
          value_num DOUBLE, value_text TEXT);
        """;
        cmd.ExecuteNonQuery();
        using (var migrate = conn.CreateCommand())
        {
            // Existing projects were created before raw_xml existed; CREATE TABLE IF NOT EXISTS
            // is a no-op for them, so add the column here. No-op when already present.
            migrate.CommandText = """
              ALTER TABLE blocking_reports ADD COLUMN IF NOT EXISTS raw_xml TEXT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS events_plan_profiles BIGINT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS plan_parse_failures BIGINT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS plan_write_failures BIGINT;
              ALTER TABLE normalized_queries ADD COLUMN IF NOT EXISTS target_object TEXT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS sql_text_policy TEXT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS sql_text_sanitizer_version INTEGER;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS sql_text_sanitize_failures BIGINT;
              ALTER TABLE blocking_reports ADD COLUMN IF NOT EXISTS source TEXT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS events_server_diagnostics BIGINT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS events_server_diagnostics_unhandled BIGINT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS server_diagnostics_parse_failures BIGINT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS server_diagnostics_embedded_blocking BIGINT;
              ALTER TABLE ingestion_runs ADD COLUMN IF NOT EXISTS server_diagnostics_embedded_blocking_failures BIGINT;
              """;
            migrate.ExecuteNonQuery();
        }
        CreateQdsSchema(conn);
        CreateObfuscationSchema(conn);
        CreatePlanSchema(conn);
    }

    private long Scalar(string sql)
    {
        using var c = Connection.CreateCommand(); c.CommandText = sql;
        var v = c.ExecuteScalar();
        return v is null or DBNull ? 0 : Convert.ToInt64(v);
    }

    /// <summary>
    /// Vrai si au moins une signature porte une classification antérieure au normaliseur courant.
    /// Sert aux hôtes à suggérer <c>reclassify</c>, jamais à bloquer une commande.
    /// </summary>
    public bool HasStaleClassification() =>
        Scalar($"SELECT count(*) FROM normalized_queries WHERE normalizer_version < {QueryNormalizer.Version}") > 0;

    /// <summary>
    /// L'identifiant qu'attribuera le prochain BeginRun, sans le consommer. Permet aux hôtes
    /// de résoudre le dossier d'artefacts du run avant de lancer l'ingestion.
    /// Idempotent : appels répétés sans BeginRun intercalé renvoient la même valeur.
    /// </summary>
    public long PeekNextRunId()
    {
        if (_nextRunId < 0) _nextRunId = Scalar("SELECT COALESCE(MAX(run_id),0) FROM ingestion_runs") + 1;
        return _nextRunId;
    }

    public long BeginRun(string sourcePath, int filesCount, long bytesTotal, string redactionPolicy,
        SqlTextSanitization sqlText = SqlTextSanitization.Raw)
    {
        if (_nextRunId < 0) _nextRunId = Scalar("SELECT COALESCE(MAX(run_id),0) FROM ingestion_runs") + 1;
        long runId = _nextRunId++;
        using var c = Connection.CreateCommand();
        c.CommandText = """
          INSERT INTO ingestion_runs(run_id, source_path, files_count, bytes_total, started_at,
            finished_at, events_read, events_mapped, events_unmapped, events_cleaned,
            tokenize_failures, events_blocking, events_deadlocks, blocking_parse_failures,
            normalizer_version, redaction_policy,
            events_plan_profiles, plan_parse_failures, plan_write_failures,
            sql_text_policy, sql_text_sanitizer_version, sql_text_sanitize_failures,
            events_server_diagnostics, events_server_diagnostics_unhandled,
            server_diagnostics_parse_failures,
            server_diagnostics_embedded_blocking, server_diagnostics_embedded_blocking_failures)
          VALUES ($id,$src,$fc,$bt, now(), NULL, 0,0,0,0,0,0,0,0, $nv, $rp, 0,0,0, $stp, $stv, 0,
                  0,0,0,0,0)
          """;
        Add(c, "$id", runId); Add(c, "$src", sourcePath); Add(c, "$fc", filesCount);
        Add(c, "$bt", bytesTotal); Add(c, "$nv", QueryNormalizer.Version); Add(c, "$rp", redactionPolicy);
        Add(c, "$stp", sqlText.ToString().ToLowerInvariant()); Add(c, "$stv", SqlTextSanitizer.Version);
        c.ExecuteNonQuery();
        return runId;
    }

    public long NextExecutionId()
    {
        if (_nextExecutionId < 0) _nextExecutionId = Scalar("SELECT COALESCE(MAX(execution_id),0) FROM executions");
        return ++_nextExecutionId;
    }

    /// <summary>
    /// Écrit un lot d'exécutions, leurs paramètres et leurs signatures dans une transaction.
    /// Exécutions et paramètres passent par l'appender DuckDB ; les signatures sont réduites en
    /// mémoire à une ligne par empreinte, puis fusionnées par un seul INSERT … ON CONFLICT.
    /// L'écriture ligne à ligne qu'elle remplace tenait 53 lignes par seconde.
    /// Règle conservée : first_seen_at et le reste de la signature viennent de la première
    /// arrivée, last_seen_at de la dernière arrivée, dans l'ordre du lot et non dans le temps.
    /// </summary>
    public void InsertBatch(long runId, IReadOnlyList<PreparedRow> rows)
    {
        if (rows.Count == 0) return;
        using var tx = Connection.BeginTransaction();
        using (var executions = Connection.CreateAppender("executions"))
        using (var parameters = Connection.CreateAppender("execution_parameters"))
        {
            foreach (var r in rows)
            {
                long id = NextExecutionId();
                AppendExecution(executions, id, runId, r);
                foreach (var p in r.Parameters) AppendParameter(parameters, id, p);
            }
        }
        MergeSignatures(tx, rows);
        tx.Commit();
    }

    private static void AppendExecution(DuckDBAppender a, long id, long runId, PreparedRow r)
    {
        var e = r.Event;
        a.CreateRow()
            .AppendValue(id).AppendValue(runId).AppendValue(e.CapturedAt).AppendValue(e.EventName)
            .AppendValue(e.EventClass.ToString()).AppendValue(e.ObjectName).AppendValue(e.IsSystem)
            .AppendValue(e.DatabaseName).AppendValue(e.LoginName).AppendValue(e.ClientHostname)
            .AppendValue(e.ClientAppName).AppendValue(e.SessionId).AppendValue(e.DurationUs)
            .AppendValue(e.CpuTimeUs).AppendValue(e.LogicalReads).AppendValue(e.PhysicalReads)
            .AppendValue(e.Writes).AppendValue(e.RowCount).AppendValue(e.QueryHash)
            .AppendValue(e.QueryPlanHash).AppendValue(e.SqlTextRaw).AppendValue(r.Normalized.NormalizedHash)
            .AppendValue(e.XeFileName).AppendValue(e.FileOffset)
            .EndRow();
    }

    private static void AppendParameter(DuckDBAppender a, long execId, PreparedParameter p) =>
        a.CreateRow()
            .AppendValue(execId).AppendValue(p.Ordinal).AppendValue(p.Name).AppendValue(p.SourceKind)
            .AppendValue(p.TypeGuess).AppendValue(p.Value).AppendValue(p.Redacted).AppendValue(p.Truncated)
            .AppendValue(p.Confidence)
            .EndRow();

    private void MergeSignatures(DuckDBTransaction tx, IReadOnlyList<PreparedRow> rows)
    {
        // Une entrée par empreinte, dans l'ordre de première arrivée : la première ligne porte
        // la signature et first_seen_at, la dernière arrivée donne last_seen_at.
        var order = new List<string>();
        var first = new Dictionary<string, PreparedRow>(StringComparer.Ordinal);
        var last = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            var h = r.Normalized.NormalizedHash;
            if (first.TryAdd(h, r)) order.Add(h);
            last[h] = r.Event.CapturedAt;
        }

        using (var c = Connection.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = """
              CREATE TEMP TABLE IF NOT EXISTS signature_stage (
                normalized_hash TEXT, normalized_sql TEXT, statement_kind TEXT, primary_table TEXT,
                target_object TEXT, first_seen_at TIMESTAMP, last_seen_at TIMESTAMP);
              DELETE FROM signature_stage;
              """;
            c.ExecuteNonQuery();
        }

        using (var stage = Connection.CreateAppender("temp", "main", "signature_stage"))
        {
            foreach (var h in order)
            {
                var n = first[h].Normalized;
                stage.CreateRow()
                    .AppendValue(h).AppendValue(n.NormalizedSql).AppendValue(n.StatementKind)
                    .AppendValue(n.PrimaryTable).AppendValue(n.TargetObject)
                    .AppendValue(first[h].Event.CapturedAt).AppendValue(last[h])
                    .EndRow();
            }
        }

        using var merge = Connection.CreateCommand();
        merge.Transaction = tx;
        merge.CommandText = """
          INSERT INTO normalized_queries
                (normalized_hash, normalized_sql, statement_kind, primary_table,
                 target_object, normalizer_version, first_seen_at, last_seen_at)
          SELECT normalized_hash, normalized_sql, statement_kind, primary_table,
                 target_object, $ver, first_seen_at, last_seen_at
          FROM signature_stage
          ON CONFLICT (normalized_hash) DO UPDATE SET last_seen_at = EXCLUDED.last_seen_at
          """;
        // La version passe en paramètre, pas par l'appender : une constante int y choisit la
        // surcharge AppendValue(sbyte?) et n'écrit qu'un octet dans une colonne INTEGER.
        Add(merge, "$ver", QueryNormalizer.Version);
        merge.ExecuteNonQuery();
    }

    public void FinishRun(long runId, long read, long mapped, long unmapped, long cleaned,
        long tokenizeFailures, long blocking, long deadlocks, long blockingParseFailures,
        long planProfiles = 0, long planParseFailures = 0, long planWriteFailures = 0,
        long sqlTextSanitizeFailures = 0,
        long serverDiagnostics = 0, long serverDiagnosticsUnhandled = 0,
        long serverDiagnosticsParseFailures = 0,
        long embeddedBlocking = 0, long embeddedBlockingFailures = 0)
    {
        using var c = Connection.CreateCommand();
        c.CommandText = """
          UPDATE ingestion_runs SET finished_at=now(), events_read=$r, events_mapped=$m,
            events_unmapped=$u, events_cleaned=$c, tokenize_failures=$tf,
            events_blocking=$bl, events_deadlocks=$dl, blocking_parse_failures=$bpf,
            events_plan_profiles=$pp, plan_parse_failures=$ppf, plan_write_failures=$pwf,
            sql_text_sanitize_failures=$stsf,
            events_server_diagnostics=$sd, events_server_diagnostics_unhandled=$sdu,
            server_diagnostics_parse_failures=$sdf,
            server_diagnostics_embedded_blocking=$eb,
            server_diagnostics_embedded_blocking_failures=$ebf
          WHERE run_id=$id
          """;
        Add(c, "$r", read); Add(c, "$m", mapped); Add(c, "$u", unmapped); Add(c, "$c", cleaned);
        Add(c, "$tf", tokenizeFailures); Add(c, "$bl", blocking); Add(c, "$dl", deadlocks);
        Add(c, "$bpf", blockingParseFailures);
        Add(c, "$pp", planProfiles); Add(c, "$ppf", planParseFailures); Add(c, "$pwf", planWriteFailures);
        Add(c, "$stsf", sqlTextSanitizeFailures);
        Add(c, "$sd", serverDiagnostics); Add(c, "$sdu", serverDiagnosticsUnhandled);
        Add(c, "$sdf", serverDiagnosticsParseFailures);
        Add(c, "$eb", embeddedBlocking); Add(c, "$ebf", embeddedBlockingFailures);
        Add(c, "$id", runId);
        c.ExecuteNonQuery();
    }

    // DuckDB.NET 1.5.3: ParameterName must NOT include the leading '$';
    // the SQL placeholder uses $name but the parameter collection matches by name without prefix.
    private static void Add(System.Data.IDbCommand c, string name, object? value)
    {
        var p = c.CreateParameter();
        p.ParameterName = name.TrimStart('$');
        p.Value = value ?? DBNull.Value;
        c.Parameters.Add(p);
    }

    private long _nextBlockingReportId = -1;

    public long NextBlockingReportId()
    {
        if (_nextBlockingReportId < 0)
            _nextBlockingReportId = Scalar("SELECT COALESCE(MAX(report_id),0) FROM blocking_reports");
        return ++_nextBlockingReportId;
    }

    private long _nextDeadlockReportId = -1;

    public long NextDeadlockReportId()
    {
        if (_nextDeadlockReportId < 0)
            _nextDeadlockReportId = Scalar("SELECT COALESCE(MAX(report_id),0) FROM deadlock_reports");
        return ++_nextDeadlockReportId;
    }

    public long NextHealthCycleId()
    {
        if (_nextHealthCycleId < 0)
            _nextHealthCycleId = Scalar("SELECT COALESCE(MAX(cycle_id),0) FROM health_cycles");
        return ++_nextHealthCycleId;
    }

    public long NextHealthSampleId()
    {
        if (_nextHealthSampleId < 0)
            _nextHealthSampleId = Scalar("SELECT COALESCE(MAX(sample_id),0) FROM health_samples");
        return ++_nextHealthSampleId;
    }

    /// <summary>
    /// Ecrit un lot de cycles et tous leurs enfants en une transaction. Un echantillon non gere
    /// garde sa ligne dans <c>health_samples</c> avec <c>handled = false</c> et n'a pas d'enfants :
    /// c'est ce qui fait qu'un composant inconnu est visible plutot que perdu.
    /// </summary>
    public void InsertHealthCycles(long runId, IReadOnlyList<HealthCycle> cycles)
    {
        using var tx = Connection.BeginTransaction();
        foreach (var cycle in cycles)
        {
            long cycleId = NextHealthCycleId();
            Exec(tx, """
              INSERT INTO health_cycles (cycle_id, run_id, cycle_at, series_key)
              VALUES ($cid,$run,$at,$sk)
              """, ("$cid", cycleId), ("$run", runId), ("$at", cycle.CycleAt), ("$sk", cycle.SeriesKey));

            foreach (var sample in cycle.Samples)
            {
                long sid = NextHealthSampleId();
                Exec(tx, """
                  INSERT INTO health_samples
                        (sample_id, cycle_id, run_id, captured_at, component, state, handled)
                  VALUES ($sid,$cid,$run,$ts,$comp,$state,$h)
                  """,
                  ("$sid", sid), ("$cid", cycleId), ("$run", runId), ("$ts", sample.CapturedAt),
                  ("$comp", sample.Component), ("$state", (object?)sample.State),
                  ("$h", sample.Outcome == DiagnosticsOutcome.Parsed));

                foreach (var m in sample.Metrics)
                    Exec(tx, "INSERT INTO health_metrics (sample_id,name,value_num,value_big,value_text) VALUES ($s,$n,$vn,$vb,$vt)",
                        ("$s", sid), ("$n", m.Name), ("$vn", (object?)m.ValueNum),
                        ("$vb", (object?)m.ValueBig), ("$vt", (object?)m.ValueText));

                foreach (var w in sample.Waits)
                    Exec(tx, "INSERT INTO health_waits (sample_id,preemptive,ranking,wait_type,waits,avg_wait_us,max_wait_us) VALUES ($s,$p,$r,$wt,$w,$a,$m)",
                        ("$s", sid), ("$p", w.Preemptive), ("$r", w.Ranking), ("$wt", w.WaitType),
                        ("$w", w.Waits), ("$a", w.AvgWaitUs), ("$m", w.MaxWaitUs));

                foreach (var q in sample.CpuRequests)
                    Exec(tx, "INSERT INTO health_cpu_requests (sample_id,session_id,request_id,command,cpu_time_us,cpu_utilization,task_address) VALUES ($s,$si,$ri,$c,$ct,$cu,$ta)",
                        ("$s", sid), ("$si", (object?)q.SessionId), ("$ri", (object?)q.RequestId),
                        ("$c", (object?)q.Command), ("$ct", (object?)q.CpuTimeUs),
                        ("$cu", (object?)q.CpuUtilization), ("$ta", (object?)q.TaskAddress));

                foreach (var t in sample.PendingTasks)
                    Exec(tx, "INSERT INTO health_pending_tasks (sample_id,entry_point,task_count) VALUES ($s,$e,$c)",
                        ("$s", sid), ("$e", t.EntryPoint), ("$c", t.TaskCount));

                foreach (var i in sample.PendingIo)
                    Exec(tx, "INSERT INTO health_pending_io (sample_id,duration_us,file_path,handle,offset_bytes) VALUES ($s,$d,$f,$h,$o)",
                        ("$s", sid), ("$d", (object?)i.DurationUs), ("$f", (object?)i.FilePath),
                        ("$h", (object?)i.Handle), ("$o", (object?)i.OffsetBytes));

                foreach (var e in sample.MemoryEntries)
                    Exec(tx, "INSERT INTO health_memory_entries (sample_id,report_name,unit,description,value_num,value_text) VALUES ($s,$rn,$u,$d,$vn,$vt)",
                        ("$s", sid), ("$rn", e.ReportName), ("$u", (object?)e.Unit),
                        ("$d", e.Description), ("$vn", (object?)e.ValueNum), ("$vt", (object?)e.ValueText));
            }
        }
        tx.Commit();
    }

    private void Exec(DuckDBTransaction tx, string sql, params (string Name, object? Value)[] ps)
    {
        using var c = Connection.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        foreach (var (n, v) in ps) Add(c, n, v);
        c.ExecuteNonQuery();
    }

    public void InsertBlockingBatch(long runId, IReadOnlyList<PreparedBlockingReport> reports)
    {
        using var tx = Connection.BeginTransaction();
        foreach (var pr in reports)
        {
            long id = NextBlockingReportId();
            using (var c = Connection.CreateCommand())
            {
                c.Transaction = tx;
                // Liste de colonnes nommee, pas positionnelle : un INSERT positionnel casse a la
                // premiere colonne ajoutee, et la migration ci-dessus en ajoute une.
                c.CommandText = """
                  INSERT INTO blocking_reports
                        (report_id, run_id, captured_at, monitor_loop, database_id, raw_xml, source)
                  VALUES ($id,$run,$ts,$loop,$db,$raw,$src)
                  """;
                Add(c, "$id", id); Add(c, "$run", runId); Add(c, "$ts", pr.Report.CapturedAt);
                Add(c, "$loop", (object?)pr.Report.MonitorLoop); Add(c, "$db", (object?)pr.Report.DatabaseId);
                Add(c, "$raw", (object?)pr.RawXml); Add(c, "$src", pr.Source);
                c.ExecuteNonQuery();
            }
            InsertBlockingProcess(tx, id, "blocked", pr.Blocked, pr.Report.CapturedAt);
            InsertBlockingProcess(tx, id, "blocking", pr.Blocking, pr.Report.CapturedAt);
        }
        tx.Commit();
    }

    private void InsertBlockingProcess(DuckDBTransaction tx, long reportId, string role, PreparedBlockingProcess p, DateTime capturedAt)
    {
        var proc = p.Process;
        using var c = Connection.CreateCommand(); c.Transaction = tx;
        c.CommandText = """
          INSERT INTO blocking_processes VALUES ($rid,$role,$spid,$ecid,$status,$wrr,$wrt,$oid,$hobt,
            $wus,$lm,$iso,$tc,$app,$host,$login,$buf,$fp)
          """;
        Add(c, "$rid", reportId); Add(c, "$role", role); Add(c, "$spid", (object?)proc.Spid);
        Add(c, "$ecid", (object?)proc.Ecid); Add(c, "$status", (object?)proc.Status);
        Add(c, "$wrr", (object?)proc.WaitResourceRaw); Add(c, "$wrt", proc.WaitResourceType.ToString());
        Add(c, "$oid", (object?)proc.ObjectId); Add(c, "$hobt", (object?)proc.HobtId);
        Add(c, "$wus", (object?)proc.WaitTimeUs); Add(c, "$lm", (object?)proc.LockMode);
        Add(c, "$iso", (object?)proc.IsolationLevel); Add(c, "$tc", (object?)proc.TranCount);
        Add(c, "$app", (object?)proc.ClientApp); Add(c, "$host", (object?)proc.HostName);
        Add(c, "$login", (object?)proc.LoginName); Add(c, "$buf", (object?)p.StoredInputBuf);
        Add(c, "$fp", (object?)proc.InputBufFingerprint);
        c.ExecuteNonQuery();
        if (p.Normalized is { } n)
        {
            using var u = Connection.CreateCommand(); u.Transaction = tx;
            u.CommandText = """
              INSERT INTO normalized_queries
                    (normalized_hash, normalized_sql, statement_kind, primary_table,
                     target_object, normalizer_version, first_seen_at, last_seen_at)
              VALUES ($h,$sql,$kind,$tbl,$obj,$ver,$ts,$ts)
              ON CONFLICT (normalized_hash) DO UPDATE SET last_seen_at = EXCLUDED.last_seen_at
              """;
            Add(u, "$h", n.NormalizedHash); Add(u, "$sql", n.NormalizedSql); Add(u, "$kind", n.StatementKind);
            Add(u, "$tbl", (object?)n.PrimaryTable); Add(u, "$obj", (object?)n.TargetObject);
            Add(u, "$ver", QueryNormalizer.Version); Add(u, "$ts", capturedAt);
            u.ExecuteNonQuery();
        }
    }

    public void InsertDeadlockBatch(long runId, IReadOnlyList<DeadlockReport> reports)
    {
        using var tx = Connection.BeginTransaction();
        foreach (var d in reports)
        {
            long id = NextDeadlockReportId();
            using var c = Connection.CreateCommand(); c.Transaction = tx;
            c.CommandText = "INSERT INTO deadlock_reports VALUES ($id,$run,$ts,$v,$p,$g)";
            Add(c, "$id", id); Add(c, "$run", runId); Add(c, "$ts", d.CapturedAt);
            Add(c, "$v", string.Join(',', d.VictimSpids)); Add(c, "$p", string.Join(',', d.ParticipantSpids));
            Add(c, "$g", d.GraphXmlRedacted);
            c.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void Dispose() => Connection.Dispose();
}
