// tests/SqlFerret.Core.Tests/BlockingBatchWriteTests.cs
using System.Diagnostics;
using SqlFerret.Core.Ingestion;
using SqlFerret.Core.Model;
using SqlFerret.Core.Parameters;
using SqlFerret.Core.Storage;
using Xunit;

public sealed class BlockingBatchWriteTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sf_{Guid.NewGuid():N}.duckdb");

    public void Dispose() { if (File.Exists(_path)) File.Delete(_path); }

    private static readonly DateTime T = new(2026, 1, 1, 12, 0, 0);

    private static object? Scalar(DuckDbProject p, string sql)
    {
        using var c = p.Connection.CreateCommand();
        c.CommandText = sql;
        var v = c.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    private static string Xml(int spid, string blockedBuf, string blockingBuf) =>
        $"<blocked-process-report monitorLoop=\"{spid}\">" +
        $"<blocked-process><process spid=\"{spid}\" waitresource=\"OBJECT: 5:99:0\" waittime=\"5000\">" +
        $"<inputbuf>{blockedBuf}</inputbuf></process></blocked-process>" +
        $"<blocking-process><process spid=\"118\"><inputbuf>{blockingBuf}</inputbuf></process></blocking-process>" +
        "</blocked-process-report>";

    private static (IXeEventData, string, long) Blocked(int spid, DateTime at, string blockedBuf, string blockingBuf) =>
        (new FakeEvent("blocked_process_report", at,
            new Dictionary<string, object?> { ["blocked_process"] = Xml(spid, blockedBuf, blockingBuf) },
            new Dictionary<string, object?>()), "s.xel", 0L);

    private static (IXeEventData, string, long) Deadlock(int spid, DateTime at) =>
        (new FakeEvent("xml_deadlock_report", at,
            new Dictionary<string, object?>
            {
                ["xml_report"] = $"<deadlock><victim-list><victimProcess id=\"p1\"/></victim-list><process-list>" +
                    $"<process id=\"p1\" spid=\"{spid}\"/><process id=\"p2\" spid=\"118\"/></process-list></deadlock>",
            },
            new Dictionary<string, object?>()), "s.xel", 0L);

    private static (IXeEventData, string, long) Statement(DateTime at, string sql) =>
        (new FakeEvent("sql_batch_completed", at,
            new Dictionary<string, object?> { ["batch_text"] = sql, ["duration"] = 10L },
            new Dictionary<string, object?>()), "s.xel", 0L);

    [Fact]
    public void Every_column_lands_in_its_place()
    {
        using var p = DuckDbProject.Open(_path);
        var run = p.BeginRun("logs/", 1, 0, "off");
        var full = new BlockingProcess(201, 3, "suspended", "KEY: 5:72057594 (x)", WaitResourceType.Key,
            99L, 72057594L, 3_200_000L, "U", "read committed (2)", 2, "SampleApp", "app-host", "app_login",
            "raw", "fp_blocked");
        var empty = new BlockingProcess(null, null, null, null, WaitResourceType.Other,
            null, null, null, null, null, null, null, null, null, null, null);

        p.InsertBlockingBatch(run, [new PreparedBlockingReport(
            new BlockingReport(T, 70_000, 40_000, full, empty),
            new PreparedBlockingProcess(full, null, "stored"), new PreparedBlockingProcess(empty, null, null),
            RawXml: "<x/>", Source: "diagnostics")]);

        Assert.Equal($"1|{run}|2026-01-01 12:00:00|70000|40000|<x/>|diagnostics", Scalar(p, """
          SELECT concat_ws('|', report_id, run_id, captured_at, monitor_loop, database_id, raw_xml, source)
          FROM blocking_reports
          """));
        Assert.Equal(
            "1|201|3|suspended|KEY: 5:72057594 (x)|Key|99|72057594|3200000|U|read committed (2)|2|SampleApp|app-host|app_login|stored|fp_blocked",
            Scalar(p, """
              SELECT concat_ws('|', report_id, spid, ecid, status, wait_resource_raw, wait_resource_type,
                     object_id, hobt_id, wait_time_us, lock_mode, isolation_level, trancount, client_app,
                     host_name, login_name, inputbuf, inputbuf_fingerprint)
              FROM blocking_processes WHERE role = 'blocked'
              """));
        // concat_ws saute les NULL : il ne doit rester que le rapport et le type de ressource.
        Assert.Equal("1|Other", Scalar(p, """
          SELECT concat_ws('|', report_id, spid, ecid, status, wait_resource_raw, wait_resource_type,
                 object_id, hobt_id, wait_time_us, lock_mode, isolation_level, trancount, client_app,
                 host_name, login_name, inputbuf, inputbuf_fingerprint)
          FROM blocking_processes WHERE role = 'blocking'
          """));
    }

    [Fact]
    public void Reports_beyond_one_batch_are_all_written_in_arrival_order()
    {
        using var p = DuckDbProject.Open(_path);
        var events = Enumerable.Range(1, 7)
            .Select(i => Blocked(200 + i, T.AddSeconds(i), "select 1", "select 2"));

        var res = new IngestionService(p, new IngestionOptions(RedactionMode.Off, [], BatchSize: 3))
            .Ingest("logs/", events);

        Assert.Equal(7, res.Blocking);
        Assert.Equal("1:201,2:202,3:203,4:204,5:205,6:206,7:207", Scalar(p, """
          SELECT string_agg(report_id || ':' || spid, ',' ORDER BY report_id)
          FROM blocking_processes WHERE role = 'blocked'
          """));
        Assert.Equal(7L, Scalar(p, "SELECT count(*) FROM blocking_reports"));
    }

    [Fact]
    public void A_signature_shared_with_statements_keeps_its_dates()
    {
        using var p = DuckDbProject.Open(_path);

        // Les rapports en attente sont ecrits avant le lot d'instructions : la signature garde la
        // date du premier rapport, et last_seen_at celle de la derniere instruction.
        new IngestionService(p, new IngestionOptions(RedactionMode.Off, [])).Ingest("logs/", [
            Blocked(201, T, "select a from dbo.W", "select a from dbo.W"),
            Statement(T.AddSeconds(5), "select a from dbo.W"),
            Blocked(202, T.AddSeconds(3), "select a from dbo.W", "select a from dbo.W"),
        ]);

        Assert.Equal(1L, Scalar(p, "SELECT count(*) FROM normalized_queries"));
        Assert.Equal(T, Scalar(p, "SELECT first_seen_at FROM normalized_queries"));
        Assert.Equal(T.AddSeconds(5), Scalar(p, "SELECT last_seen_at FROM normalized_queries"));
    }

    [Fact]
    public void Deadlocks_beyond_one_batch_are_all_written_in_arrival_order()
    {
        using var p = DuckDbProject.Open(_path);
        var events = Enumerable.Range(1, 7).Select(i => Deadlock(200 + i, T.AddSeconds(i)));

        var res = new IngestionService(p, new IngestionOptions(RedactionMode.Masked, [], BatchSize: 3))
            .Ingest("logs/", events);

        Assert.Equal(7, res.Deadlocks);
        Assert.Equal("1:201,2:202,3:203,4:204,5:205,6:206,7:207", Scalar(p,
            "SELECT string_agg(report_id || ':' || split_part(participant_spids, ',', 1), ',' ORDER BY report_id) FROM deadlock_reports"));
        Assert.Equal("7|1|2026-01-01 12:00:07||207,118|<redacted/>", Scalar(p, """
          SELECT concat_ws('|', report_id, run_id, captured_at, victim_spids, participant_spids, graph_xml)
          FROM deadlock_reports WHERE report_id = 7
          """));
    }

    [Fact]
    public void Five_thousand_deadlocks_import_in_seconds()
    {
        using var p = DuckDbProject.Open(_path);
        var events = Enumerable.Range(0, 5000).Select(i => Deadlock(200 + i % 50, T.AddSeconds(i)));

        var sw = Stopwatch.StartNew();
        new IngestionService(p, new IngestionOptions(RedactionMode.Off, [])).Ingest("logs/", events);
        sw.Stop();

        Assert.Equal(5_000L, Scalar(p, "SELECT count(*) FROM deadlock_reports"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"5 000 deadlocks importes en {sw.Elapsed.TotalSeconds:F1} s");
    }

    /// <summary>
    /// Une transaction par rapport ecrivait 67 rapports par seconde (1 410 rapports en 21 s).
    /// Le seuil est large pour une CI lente : il attrape un retour a l'ecriture rapport par
    /// rapport, pas une regression de 20 %.
    /// </summary>
    [Fact]
    public void Five_thousand_reports_import_in_seconds()
    {
        using var p = DuckDbProject.Open(_path);
        var events = Enumerable.Range(0, 5000)
            .Select(i => Blocked(200 + i % 50, T.AddSeconds(i), $"update dbo.W set a = {i % 20}", "select 1"));

        var sw = Stopwatch.StartNew();
        new IngestionService(p, new IngestionOptions(RedactionMode.Off, [])).Ingest("logs/", events);
        sw.Stop();

        Assert.Equal(10_000L, Scalar(p, "SELECT count(*) FROM blocking_processes"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"5 000 rapports importes en {sw.Elapsed.TotalSeconds:F1} s");
    }
}
