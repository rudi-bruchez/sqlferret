// src/SqlFerret.Core/Analysis/BlockingResults.cs
namespace SqlFerret.Core.Analysis;

public record BlockingOverview(long ReportCount, long DeadlockCount, DateTime? FirstAt, DateTime? LastAt);
public record LocalityStat(string WaitResourceType, long Count, double Pct);
public record ContentionStat(string Key, long Count);
/// <summary>Count : rapports. WaitUs : temps d'attente que ces rapports representent, chaque attente comptee une fois.</summary>
public record BlockingStat(string Fingerprint, string NormalizedSql, long Count, long WaitUs = 0);
/// <summary>Distribution sur les attentes, pas sur les rapports. SharedLockUs : attentes de verrous S ou
/// IS. SleepingHeadUs : attente dont la tete de chaine dormait avec une transaction ouverte.</summary>
public record WaitTimeDist(long P50Us, long P95Us, long MaxUs,
    long Waits = 0, long TotalUs = 0, long SharedLockUs = 0, long SleepingHeadUs = 0);
/// <summary>Une transaction en tete de chaine et l'attente de toutes les sessions derriere elle.
/// ObservedIdleUs : plus longue duree pendant laquelle les rapports l'ont vue endormie sur le meme
/// dernier lot, donc un minimum. LastStatement n'est pas forcement ce qui a pose les verrous.</summary>
public record HeadBlockerStat(int Spid, long? TransactionId, string? DatabaseName, string? ClientApp,
    string? HostName, string? LoginName, DateTime FirstAt, DateTime LastAt, long WaitUs, long Victims,
    double SleepingPct, long? ObservedIdleUs, string? LastStatement);
public record ChainStat(int? MonitorLoop, int Depth, int? HeadSpid, long EdgeCount);

public record BlockingSample(string Fingerprint, IReadOnlyList<SqlFerret.Core.Model.BlockingReport> Reports);

public record BlockingDigestResult(
    BlockingOverview Overview, IReadOnlyList<LocalityStat> Locality,
    IReadOnlyList<ContentionStat> TopObjects, IReadOnlyList<BlockingStat> TopBlockers,
    IReadOnlyList<BlockingStat> TopBlocked, IReadOnlyList<ContentionStat> LockModes,
    IReadOnlyList<ContentionStat> IsolationLevels, WaitTimeDist WaitTimes,
    IReadOnlyList<ContentionStat> Chains, IReadOnlyList<BlockingSample> Samples,
    IReadOnlyList<HeadBlockerStat>? HeadBlockers = null);

public record BlockingDigestEnvelope(int SchemaVersion, BlockingDigestResult Digest);
