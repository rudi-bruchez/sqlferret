// tests/SqlFerret.Core.Tests/ParallelNormalizationTests.cs
using SqlFerret.Core.Ingestion;
using SqlFerret.Core.Normalization;
using SqlFerret.Core.Parameters;
using SqlFerret.Core.Storage;
using Xunit;

/// <summary>
/// L'ingestion normalise chaque lot en parallèle et garde en cache les textes déjà vus. Ni l'un
/// ni l'autre ne doit changer une ligne écrite : ces tests comparent le projet produit à ce que
/// donne QueryNormalizer appelé une fois par événement, dans l'ordre d'arrivée.
/// </summary>
public class ParallelNormalizationTests : IDisposable
{
    private readonly List<string> _paths = [];

    public void Dispose()
    {
        foreach (var p in _paths)
            foreach (var f in new[] { p, p + ".wal" })
                if (File.Exists(f)) File.Delete(f);
    }

    private string NewPath()
    {
        var p = Path.Combine(Path.GetTempPath(), $"sf_{Guid.NewGuid():N}.duckdb");
        _paths.Add(p);
        return p;
    }

    /// <summary>
    /// Des formes répétées (le cache sert), des littéraux différents sur une même forme, du SQL
    /// invalide (échec de découpage, repli), et des horodatages qui ne suivent pas l'ordre
    /// d'arrivée, pour que la règle first_seen_at / last_seen_at soit exercée.
    /// </summary>
    private static List<(IXeEventData, string, long)> Workload(int count)
    {
        var shapes = new Func<int, string>[]
        {
            i => $"SELECT * FROM AppSchema.WidgetScaling WHERE WidgetId = {i % 50}",
            i => "exec AppSchema.WidgetRecalc @WidgetId = 1",
            i => $"UPDATE AppSchema.WidgetRecalc SET Code = 'G{i % 7}' WHERE TenantId = {i % 3}",
            i => $"select @@@ not sql (( {i % 4}",
            i => $"INSERT INTO AppSchema.WidgetScaling (WidgetId, Code) VALUES ({i}, N'x{i}')",
            i => $"SELECT count(*) FROM AppSchema.WidgetRecalc WHERE Code IN ('a', 'b', 'c{i % 5}')",
        };
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0);
        var list = new List<(IXeEventData, string, long)>(count);
        for (int i = 0; i < count; i++)
        {
            var sql = shapes[i % shapes.Length](i);
            var at = t0.AddSeconds((i * 7919) % 3600);   // désordonné par rapport à l'arrivée
            list.Add((new FakeEvent("sql_batch_completed", at,
                new Dictionary<string, object?> { ["batch_text"] = sql, ["duration"] = 1000L + i },
                new Dictionary<string, object?> { ["database_name"] = "AppDb", ["session_id"] = i % 9 }),
                "s_0.xel", i));
        }
        return list;
    }

    private static List<string> Rows(DuckDbProject p, string sql)
    {
        using var c = p.Connection.CreateCommand();
        c.CommandText = sql;
        using var r = c.ExecuteReader();
        var rows = new List<string>();
        while (r.Read())
        {
            var cells = new string[r.FieldCount];
            for (int i = 0; i < r.FieldCount; i++) cells[i] = r.IsDBNull(i) ? "<null>" : Convert.ToString(r.GetValue(i))!;
            rows.Add(string.Join(" | ", cells));
        }
        return rows;
    }

    [Theory]
    [InlineData(SqlTextSanitization.Raw)]
    [InlineData(SqlTextSanitization.Literals)]
    public void Parallel_ingestion_writes_what_one_normalization_per_event_gives(SqlTextSanitization sqlText)
    {
        var events = Workload(3_000);
        using var p = DuckDbProject.Open(NewPath());
        var opts = new IngestionOptions(RedactionMode.Off, [], BatchSize: 250, SqlText: sqlText,
            NormalizeParallelism: 8);

        var result = new IngestionService(p, opts).Ingest("logs/", events);

        // Référence : une normalisation par événement, dans l'ordre d'arrivée.
        long expectedFailures = 0, expectedSanitizeFailures = 0;
        var expectedExecutions = new List<string>();
        var firstSeen = new Dictionary<string, DateTime>();
        var lastSeen = new Dictionary<string, DateTime>();
        var firstSql = new Dictionary<string, string>();
        long id = 0;
        foreach (var (ev, _, _) in events)
        {
            var raw = (string)ev.Fields["batch_text"]!;
            var nq = QueryNormalizer.Normalize(raw);
            if (nq.TokenizeFailed) expectedFailures++;
            var (text, safe, failed) = SqlTextSanitizer.Apply(raw, nq, sqlText);
            if (failed) expectedSanitizeFailures++;
            expectedExecutions.Add($"{++id} | {safe.NormalizedHash} | {text}");
            firstSeen.TryAdd(safe.NormalizedHash, ev.Timestamp);
            firstSql.TryAdd(safe.NormalizedHash, safe.NormalizedSql);
            lastSeen[safe.NormalizedHash] = ev.Timestamp;
        }

        Assert.Equal(3_000, result.Mapped);
        Assert.Equal(expectedFailures, result.TokenizeFailures);
        Assert.Equal(expectedSanitizeFailures, result.SqlTextSanitizeFailures);
        Assert.True(expectedFailures > 0, "la charge doit contenir du SQL invalide");

        Assert.Equal(expectedExecutions,
            Rows(p, "SELECT execution_id, normalized_hash, sql_text_raw FROM executions ORDER BY execution_id"));

        var expectedSignatures = firstSeen.Keys.Order(StringComparer.Ordinal)
            .Select(h => $"{h} | {firstSql[h]} | {firstSeen[h]} | {lastSeen[h]}")
            .ToList();
        Assert.Equal(expectedSignatures,
            Rows(p, "SELECT normalized_hash, normalized_sql, first_seen_at, last_seen_at FROM normalized_queries ORDER BY normalized_hash COLLATE \"binary\""));
    }

    [Fact]
    public void One_worker_and_many_workers_produce_the_same_project()
    {
        var events = Workload(2_000);
        string Dump(int dop)
        {
            using var p = DuckDbProject.Open(NewPath());
            new IngestionService(p, new IngestionOptions(RedactionMode.Off, [], BatchSize: 128,
                NormalizeParallelism: dop)).Ingest("logs/", events);
            return string.Join("\n", Rows(p,
                       "SELECT execution_id, captured_at, normalized_hash, sql_text_raw, duration_us, session_id FROM executions ORDER BY execution_id"))
                   + "\n--\n"
                   + string.Join("\n", Rows(p,
                       "SELECT * FROM normalized_queries ORDER BY normalized_hash"));
        }

        Assert.Equal(Dump(1), Dump(12));
    }

    [Fact]
    public void Every_signature_carries_the_current_normalizer_version()
    {
        using var p = DuckDbProject.Open(NewPath());
        new IngestionService(p, new IngestionOptions(RedactionMode.Off, [], BatchSize: 64))
            .Ingest("logs/", Workload(1_000));

        Assert.Equal([$"{QueryNormalizer.Version}"],
            Rows(p, "SELECT DISTINCT normalizer_version FROM normalized_queries"));
        Assert.Equal(Enumerable.Range(0, 9).Select(i => i.ToString()).ToList(),
            Rows(p, "SELECT DISTINCT session_id FROM executions ORDER BY session_id"));
    }
}
