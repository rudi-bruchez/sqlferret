// tests/SqlFerret.Core.Tests/BlockingWaitsTests.cs
using SqlFerret.Cli;
using SqlFerret.Core.Analysis;
using SqlFerret.Core.Ingestion;
using SqlFerret.Core.Parameters;
using SqlFerret.Core.Storage;
using Xunit;

public sealed class BlockingWaitsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sf_{Guid.NewGuid():N}.duckdb");

    public void Dispose() { if (File.Exists(_path)) File.Delete(_path); }

    private static readonly DateTime T = new(2026, 1, 1, 12, 0, 0);

    private static string Proc(int spid, long xact, string status, string buf, string? extra = null) =>
        $"<process spid=\"{spid}\" ecid=\"0\" xactid=\"{xact}\" status=\"{status}\" trancount=\"1\" " +
        $"lastbatchcompleted=\"2026-01-01T12:59:00.120\" currentdbname=\"AppDb\" clientapp=\"SampleApp\" " +
        $"hostname=\"app-host\" loginname=\"app_login\" {extra}><inputbuf>{buf}</inputbuf></process>";

    /// <summary>Un rapport : <paramref name="victim"/> attend <paramref name="blocker"/> depuis waitMs.</summary>
    private static (IXeEventData, string, long) Report(int atSeconds, int loop, int victim, int blocker, int waitMs,
        string blockerStatus = "sleeping", string mode = "U", string res = "KEY: 5:72057594 (x)", long blockerXact = 0) =>
        (new FakeEvent("blocked_process_report", T.AddSeconds(atSeconds),
            new Dictionary<string, object?>
            {
                ["blocked_process"] = $"<blocked-process-report monitorLoop=\"{loop}\"><blocked-process>" +
                    Proc(victim, victim * 10, "suspended", $"update AppSchema.Widget set a = {victim}",
                        $"waitresource=\"{res}\" waittime=\"{waitMs}\" lockMode=\"{mode}\"") +
                    "</blocked-process><blocking-process>" +
                    Proc(blocker, blockerXact == 0 ? blocker * 10 : blockerXact, blockerStatus, "select a from AppSchema.Widget") +
                    "</blocking-process></blocked-process-report>",
            },
            new Dictionary<string, object?>()), "s.xel", 0L);

    private DuckDbProject Import(params (IXeEventData, string, long)[] events)
    {
        var db = DuckDbProject.Open(_path);
        new IngestionService(db, new IngestionOptions(RedactionMode.Masked, [])).Ingest("logs/", events);
        return db;
    }

    [Fact]
    public void Repeated_reports_of_one_wait_count_once()
    {
        // Une attente de 30 s vue trois fois, puis une seconde sur la meme ressource (le temps
        // d'attente redescend), en lecture.
        using var db = Import(
            Report(10, 1, 61, 72, 10_000), Report(20, 2, 61, 72, 20_000), Report(30, 3, 61, 72, 30_000),
            Report(60, 6, 61, 72, 12_000, mode: "S"));

        var w = new BlockingQueries(db.Connection).WaitTimes();

        Assert.Equal(2L, w.Waits);
        Assert.Equal(42_000_000L, w.TotalUs);
        Assert.Equal(30_000_000L, w.MaxUs);
        Assert.Equal(21_000_000L, w.P50Us);
        Assert.Equal(12_000_000L, w.SharedLockUs);
    }

    [Fact]
    public void The_head_of_the_chain_gets_the_wait_not_the_intermediate_blocker()
    {
        // 83 (endormi, transaction ouverte) bloque 72, qui bloque 61.
        using var db = Import(
            Report(10, 1, 72, 83, 10_000), Report(10, 1, 61, 72, 10_000, "suspended"),
            Report(20, 2, 72, 83, 20_000), Report(20, 2, 61, 72, 20_000, "suspended"));
        var q = new BlockingQueries(db.Connection);

        var head = Assert.Single(q.HeadBlockers(10));
        Assert.Equal(83, head.Spid);
        Assert.Equal(830L, head.TransactionId);
        Assert.Equal("AppDb", head.DatabaseName);
        Assert.Equal("SampleApp", head.ClientApp);
        Assert.Equal(40_000_000L, head.WaitUs);
        Assert.Equal(2L, head.Victims);
        Assert.Equal(100.0, head.SleepingPct);
        Assert.Equal(10_000_000L, head.ObservedIdleUs);   // meme dernier lot vu a T+10 et T+20
        Assert.Equal(T.AddSeconds(10), head.FirstAt);
        Assert.Equal(T.AddSeconds(20), head.LastAt);
        Assert.Contains("select", head.LastStatement, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(40_000_000L, q.WaitTimes().SleepingHeadUs);
    }

    [Fact]
    public void Two_transactions_of_one_session_are_two_heads_ranked_by_wait()
    {
        // Trois rapports courts contre un long : le classement suit l'attente, pas le nombre.
        using var db = Import(
            Report(10, 1, 61, 72, 1_000, blockerXact: 7), Report(11, 2, 61, 72, 2_000, blockerXact: 7),
            Report(12, 3, 61, 72, 3_000, blockerXact: 7),
            Report(90, 9, 62, 72, 60_000, "running", blockerXact: 8));

        var heads = new BlockingQueries(db.Connection).HeadBlockers(10);

        Assert.Equal([8L, 7L], heads.Select(h => h.TransactionId!.Value));
        Assert.Equal(0.0, heads[0].SleepingPct);
        Assert.Null(heads[0].ObservedIdleUs);
    }

    [Fact]
    public void A_blocking_cycle_terminates_and_has_no_head()
    {
        using var db = Import(Report(10, 1, 61, 72, 10_000), Report(10, 1, 72, 61, 10_000));
        var q = new BlockingQueries(db.Connection);

        Assert.Empty(q.HeadBlockers(10));
        Assert.Equal(20_000_000L, q.WaitTimes().TotalUs);
        Assert.Equal(0L, q.WaitTimes().SleepingHeadUs);
    }

    [Fact]
    public void Top_blocked_ranks_on_wait_time()
    {
        using var db = Import(Report(10, 1, 61, 72, 10_000), Report(20, 2, 61, 72, 20_000));

        var top = Assert.Single(new BlockingQueries(db.Connection).TopBlocked(10));

        Assert.Equal(2L, top.Count);
        Assert.Equal(20_000_000L, top.WaitUs);
    }

    [Fact]
    public void The_digest_shows_heads_and_one_line_per_chain_depth()
    {
        using var db = Import(Enumerable.Range(1, 50).Select(i => Report(i * 10, i, 61, 72, i * 10_000)).ToArray());

        var digest = new BlockingDigest(db.Connection).Build();
        var md = BlockingDigestMarkdown.Render(digest);

        Assert.Equal(new ContentionStat("2", 50), Assert.Single(digest.Chains));
        Assert.Contains("## Head blockers", md, StringComparison.Ordinal);
        Assert.Contains("spid 72", md, StringComparison.Ordinal);
        Assert.Contains("500 s", md, StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_imported_before_transaction_ids_says_so()
    {
        using var db = Import(Report(10, 1, 61, 72, 10_000));
        Assert.DoesNotContain("NOTE", BlockingDigestMarkdown.Render(new BlockingDigest(db.Connection).Build()), StringComparison.Ordinal);

        using var c = db.Connection.CreateCommand();
        c.CommandText = "UPDATE blocking_processes SET transaction_id = NULL, last_batch_completed = NULL, database_name = NULL";
        c.ExecuteNonQuery();

        var md = BlockingDigestMarkdown.Render(new BlockingDigest(db.Connection).Build());
        Assert.Contains("NOTE", md, StringComparison.Ordinal);
        Assert.Contains("spid 72", md, StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_without_blocking_has_an_empty_summary()
    {
        using var db = Import();
        var q = new BlockingQueries(db.Connection);

        Assert.Equal(new WaitTimeDist(0, 0, 0), q.WaitTimes());
        Assert.Empty(q.HeadBlockers(10));
    }
}
