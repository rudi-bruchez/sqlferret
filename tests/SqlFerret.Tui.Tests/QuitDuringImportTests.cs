// tests/SqlFerret.Tui.Tests/QuitDuringImportTests.cs
using System.Reflection;
using SqlFerret.Core.Config;
using SqlFerret.Core.Project;
using SqlFerret.Tui.Clipboard;
using SqlFerret.Tui.Shell;
using Terminal.Gui.App;

public class QuitDuringImportTests
{
    // The import writes through the connection Program disposes once Run returns.
    [Fact]
    public void Quitting_waits_for_the_import_to_finish()
    {
        var auditDir = Path.Combine(Path.GetTempPath(), $"sf_quit_{Guid.NewGuid():N}");
        try
        {
            using var seeded = TestProject.SeedFrom([]);
            using IApplication app = Application.Create();
            app.Init("ansi");
            var ctx = new TuiContext(app, seeded.Project, SqlFerretConfig.Load(null), new UiState(),
                new NativeClipboard(new FileFallbackClipboard(Path.GetTempPath()), null),
                Path.Combine(auditDir, "ui.json"), AuditProject.OpenOrCreate(auditDir));
            using var win = new MainWindow(ctx);
            var importing = typeof(MainWindow).GetField("_importing", BindingFlags.NonPublic | BindingFlags.Instance)!;

            importing.SetValue(win, true);
            var finished = false;
            app.AddTimeout(TimeSpan.FromMilliseconds(100), () => { app.RequestStop(); return false; });
            app.AddTimeout(TimeSpan.FromMilliseconds(600), () =>
            {
                finished = true;
                importing.SetValue(win, false);
                app.RequestStop();
                return false;
            });
            app.Run(win);

            Assert.True(finished, "the application stopped while the import was running");
        }
        finally { if (Directory.Exists(auditDir)) Directory.Delete(auditDir, recursive: true); }
    }
}
