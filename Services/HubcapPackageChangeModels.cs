namespace SteamLuaManager.Services;

public enum HubcapPackageCheckStatus
{
    Completed,
    Cached,
    AlreadyInProgress,
    MissingCredential,
    CredentialUnavailable,
    AuthenticationFailed,
    RateLimited,
    Unavailable,
    Cancelled,
    CredentialChanged,
    StateUnavailable,
    Deferred
}

public enum HubcapPackageChangeKind
{
    NoObservedChange,
    Changed,
    Unknown,
    Unavailable
}

[Flags]
public enum HubcapPackageDifference
{
    None = 0,
    Metadata = 1,
    ManifestIds = 2,
    DepotsAdded = 4,
    DepotsRemoved = 8
}

public sealed record HubcapPackageChangeResult(
    string AppId,
    string GameName,
    HubcapPackageChangeKind Kind,
    DateTimeOffset CheckedAtUtc,
    HubcapPackageDifference Differences = HubcapPackageDifference.None);

public sealed class HubcapPackageCheckReport
{
    public HubcapPackageCheckReport(
        HubcapPackageCheckStatus status,
        IReadOnlyList<HubcapPackageChangeResult> results,
        DateTimeOffset? nextCheckAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(results);
        Status = status;
        Results = Array.AsReadOnly(results.ToArray());
        NextCheckAtUtc = nextCheckAtUtc;
    }

    public HubcapPackageCheckStatus Status { get; }
    public IReadOnlyList<HubcapPackageChangeResult> Results { get; }
    public DateTimeOffset? NextCheckAtUtc { get; }
}

public sealed record HubcapManualCheckProgress(int Processed, int TotalTracked);

public sealed record HubcapManualCheckReport(
    HubcapPackageCheckStatus Status,
    int? TotalTracked,
    IReadOnlyList<HubcapPackageChangeResult> Observations,
    DateTimeOffset? RetryAtUtc = null)
{
    public int Processed => Observations.Count;
}

/// <summary>Metadata-only checks of successful Hubcap imports. Results never advance import baselines.</summary>
public interface IHubcapPackageChangeService
{
    /// <summary>The startup check reserves at most 20 games and persists its six-hour freshness window.</summary>
    Task<HubcapPackageCheckReport> CheckOnStartupAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks a snapshot of tracked games in batches, reporting only observations made in this run.</summary>
    Task<HubcapManualCheckReport> CheckAllTrackedAsync(
        IProgress<HubcapManualCheckProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
