// src/SqlFerret.Cli/BlockingDigestMarkdown.cs
using System.Text;
using SqlFerret.Core.Analysis;
using SqlFerret.Core.Config;

namespace SqlFerret.Cli;

public static class BlockingDigestMarkdown
{
    public static string Render(BlockingDigestResult d)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Blocking digest").AppendLine();
        sb.AppendLine($"- reports: {d.Overview.ReportCount}  deadlocks: {d.Overview.DeadlockCount}");
        sb.AppendLine($"- window: {d.Overview.FirstAt:u} → {d.Overview.LastAt:u}");
        var w = d.WaitTimes;
        sb.AppendLine($"- waits: {w.Waits}, total {Dur(w.TotalUs)}, p50={Dur(w.P50Us)} p95={Dur(w.P95Us)} max={Dur(w.MaxUs)}");
        sb.AppendLine($"- waiting on a shared lock (S, IS): {Pct(w.SharedLockUs, w.TotalUs)} of the wait time");
        sb.AppendLine($"- behind a sleeping session with an open transaction: {Pct(w.SleepingHeadUs, w.TotalUs)} of the wait time").AppendLine();
        sb.AppendLine("## Head blockers (transaction at the head of the chain, by wait time caused)");
        if (d.HeadBlockers?.Any(h => h.TransactionId is null) == true)
            sb.AppendLine("- NOTE: some reports were imported before transaction ids were stored, so successive transactions of one session are merged below. Import the capture again to separate them.");
        foreach (var h in d.HeadBlockers ?? [])
        {
            sb.AppendLine($"- {Dur(h.WaitUs)}: spid {h.Spid} transaction {h.TransactionId?.ToString() ?? "?"} in {S(h.DatabaseName ?? "?")}, "
                + $"{h.Victims} blocked session(s), {h.FirstAt:u} → {h.LastAt:u}");
            sb.AppendLine($"  sleeping with an open transaction in {h.SleepingPct:0}% of reports"
                + (h.ObservedIdleUs is { } idle ? $", idle for at least {Dur(idle)}" : "")
                + $"; {S(h.ClientApp)} on {S(h.HostName)} as {S(h.LoginName)}");
            sb.AppendLine($"  last statement, not necessarily the one that took the locks: `{TrimSafe(h.LastStatement ?? "")}`");
        }
        sb.AppendLine();
        sb.AppendLine("## Locality (blocked wait-resource type)");
        foreach (var l in d.Locality) sb.AppendLine($"- {S(l.WaitResourceType)}: {l.Count} ({l.Pct:0.0}%)");
        sb.AppendLine().AppendLine("## Top objects");
        foreach (var o in d.TopObjects) sb.AppendLine($"- {S(o.Key)}: {o.Count}");
        sb.AppendLine().AppendLine("## Top blockers (direct, by wait time)");
        foreach (var b in d.TopBlockers) sb.AppendLine($"- {Dur(b.WaitUs)} [{b.Count} reports] `{TrimSafe(b.NormalizedSql)}` ({S(b.Fingerprint)})");
        sb.AppendLine().AppendLine("## Top blocked (by wait time)");
        foreach (var b in d.TopBlocked) sb.AppendLine($"- {Dur(b.WaitUs)} [{b.Count} reports] `{TrimSafe(b.NormalizedSql)}`");
        sb.AppendLine().AppendLine("## Lock modes");
        foreach (var lm in d.LockModes) sb.AppendLine($"- {S(lm.Key)}: {lm.Count}");
        sb.AppendLine().AppendLine("## Isolation levels");
        foreach (var il in d.IsolationLevels) sb.AppendLine($"- {S(il.Key)}: {il.Count}");
        sb.AppendLine().AppendLine("## Chain depth (monitor passes)");
        foreach (var ch in d.Chains) sb.AppendLine($"- depth {ch.Key}: {ch.Count}");
        if (d.Samples.Count > 0)
        {
            sb.AppendLine().AppendLine("## Sample contention");
            foreach (var s in d.Samples)
            {
                sb.AppendLine().AppendLine($"### Pattern {S(s.Fingerprint)}");
                foreach (var r in s.Reports)
                {
                    sb.AppendLine($"- blocker spid={r.Blocking.Spid} `{TrimSafe(r.Blocking.InputBufRaw ?? "")}`");
                    sb.AppendLine($"  blocked spid={r.Blocked.Spid} wait_resource={S(r.Blocked.WaitResourceType.ToString())} wait_us={r.Blocked.WaitTimeUs} `{TrimSafe(r.Blocked.InputBufRaw ?? "")}`");
                }
            }
        }
        return sb.ToString();
    }

    private static string Dur(long us) => DisplayFormat.Duration(us, "s");

    private static string Pct(long part, long total) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(total == 0 ? 0 : 100.0 * part / total):0.0}%");

    private static string Trim(string s) => s.Length <= 100 ? s : s[..97] + "...";

    /// <summary>
    /// Tronque PUIS echappe. Tronquer apres l'echappement pourrait couper une sequence
    /// d'echappement en deux et rearmer le caractere qu'elle neutralisait.
    /// </summary>
    private static string TrimSafe(string s) => MarkdownText.Safe(Trim(s));

    /// <summary>Raccourci local : tout texte venu de la capture passe par la.</summary>
    private static string S(string? v) => MarkdownText.Safe(v);

    /// <summary>
    /// Returns true if <paramref name="path"/> contains a path-traversal segment (<c>..</c>).
    /// Absolute paths are allowed; only segment-exact <c>..</c> is rejected.
    /// </summary>
    public static bool HasTraversal(string path) =>
        path.Split('/', '\\').Any(seg => seg == "..");
}
