// tests/SqlFerret.Core.Tests/CliIncompleteRunTests.cs
using System.Diagnostics;
using SqlFerret.Core.Ingestion;
using SqlFerret.Core.Parameters;
using SqlFerret.Core.Project;

public class CliIncompleteRunTests
{
    private static string Stderr(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "SqlFerret.Cli.exe" : "SqlFerret.Cli"))
        { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"{args[0]} exited {p.ExitCode}: {err}{output.Result}");
        return err;
    }

    private static IEnumerable<(IXeEventData, string, long)> Events(bool interrupted)
    {
        yield return (new FakeEvent("sql_batch_completed", new DateTime(2026, 1, 1),
            new Dictionary<string, object?> { ["batch_text"] = "SELECT 1", ["duration"] = 100L },
            new Dictionary<string, object?>()), "a.xel", 0L);
        if (interrupted) throw new IOException("interrupted");
    }

    private static void Seed(string dir, bool interrupted)
    {
        using var db = AuditProject.OpenOrCreate(dir).OpenDb();
        var svc = new IngestionService(db, new IngestionOptions(RedactionMode.Full, [], BatchSize: 1));
        if (interrupted) Assert.Throws<IOException>(() => svc.Ingest("logs/", Events(true)));
        else svc.Ingest("logs/", Events(false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Every_analysis_command_says_when_an_import_did_not_finish(bool interrupted)
    {
        var root = Path.Combine(Path.GetTempPath(), $"sf_incomplete_{Guid.NewGuid():N}");
        var dir = Path.Combine(root, "p");
        var other = Path.Combine(root, "other");
        try
        {
            Seed(dir, interrupted);
            Seed(other, interrupted: false);
            string[][] commands =
            [
                ["top-slow", "--project", dir],
                ["export-blocking", "--project", dir],
                ["export-health", "--project", dir],
                ["export-events", "--project", dir, "--out", Path.Combine(root, "events")],
                ["query", "--project", dir, "--sql", "SELECT 1"],
                ["compare", "--base", other, "--target", dir],
            ];
            foreach (var command in commands)
            {
                var err = Stderr(command);
                if (interrupted) Assert.Contains("import run 1 did not finish", err);
                else Assert.DoesNotContain("did not finish", err);
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
