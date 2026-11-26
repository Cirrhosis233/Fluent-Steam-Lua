namespace SteamLuaManager.Services;

public enum HubcapAllowanceState
{
    Known,
    Unknown,
    Denied
}

public enum HubcapAllowanceDenialReason
{
    RequestsNotPermitted,
    Exhausted
}

public sealed record HubcapAllowanceSnapshot(
    HubcapAllowanceState State,
    long? Remaining,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset? RetryAt = null,
    HubcapAllowanceDenialReason? DenialReason = null);

public enum HubcapConfirmationStage
{
    Initial,
    UnknownAllowanceSecond
}

public sealed record HubcapAcquisitionPrompt(
    HubcapConfirmationStage Stage,
    HubcapAllowanceSnapshot Allowance);

public enum HubcapAcquisitionStatus
{
    Success,
    AlreadyInProgress,
    InvalidSelection,
    MissingCredential,
    CredentialUnavailable,
    AuthenticationFailed,
    RateLimited,
    AllowanceDenied,
    Cancelled,
    CredentialChanged,
    Unavailable,
    RedirectRejected,
    ImportFailed
}

public sealed record HubcapAcquisitionResult(
    HubcapAcquisitionStatus Status,
    bool Attempted,
    HubcapPackageImportResult? ImportResult = null,
    DateTimeOffset? RetryAt = null);

public sealed record HubcapAcquisitionBlock(
    HubcapAcquisitionStatus Status,
    DateTimeOffset? RetryAt = null);

public interface IHubcapAcquisitionBlockSource
{
    HubcapAcquisitionBlock? GetAcquisitionBlock();
}

public enum HubcapUsageStatus
{
    Success,
    Unknown,
    AlreadyInProgress,
    MissingCredential,
    CredentialUnavailable,
    AuthenticationFailed,
    RateLimited,
    Cancelled,
    CredentialChanged,
    Unavailable
}

public sealed record HubcapUsageSnapshot(
    long DailyUsed,
    long EffectiveDailyLimit,
    long Remaining,
    DateTimeOffset ObservedAtUtc,
    bool? CanMakeRequests);

public sealed record HubcapUsageResult(
    HubcapUsageStatus Status,
    HubcapUsageSnapshot? Snapshot = null,
    DateTimeOffset? RetryAtUtc = null);

/// <summary>Reads a quota observation without acquiring or importing a package.</summary>
public interface IHubcapUsageReader
{
    Task<HubcapUsageResult> RefreshUsageAsync(CancellationToken cancellationToken = default);
}

public interface IHubcapAcquisitionService
{
    Task<HubcapAcquisitionResult> AcquireOnceAsync(
        HubcapCatalogGame game,
        Func<HubcapAcquisitionPrompt, CancellationToken, Task<bool>> confirmAsync,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reuses the ordinary allowance and single-attempt workflow to update an existing Hubcap import.
    /// A modified local Lua requires separate approval for its exact observed contents before sending the download.
    /// </summary>
    Task<HubcapAcquisitionResult> AcquireUpdateOnceAsync(
        HubcapCatalogGame game,
        Func<HubcapAcquisitionPrompt, CancellationToken, Task<bool>> confirmAsync,
        Func<string, CancellationToken, Task<bool>> confirmBackupAndReplaceAsync,
        CancellationToken cancellationToken = default);
}
