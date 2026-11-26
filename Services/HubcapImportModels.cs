namespace SteamLuaManager.Services;

public enum HubcapPackageImportStatus
{
    Success,
    InvalidPackage,
    Collision,
    ApplyFailed,
    BaselineFailed,
    Cancelled,
    UpdateTargetUnavailable,
    LocalLuaChanged,
    BackupFailed
}

public sealed record HubcapPackageImportResult(
    HubcapPackageImportStatus Status,
    IReadOnlyList<string> AppliedFiles,
    IReadOnlyList<string> FailedFiles,
    IReadOnlyList<string> ConflictingFiles,
    string? RecoveryDirectory = null,
    HubcapImportBaseline? Baseline = null,
    string? LuaBackupPath = null);

/// <summary>The exact installed Lua observed and, if edited, approved for backup and replacement.</summary>
public sealed class HubcapPreparedUpdate
{
    internal HubcapPreparedUpdate(HubcapImportBaseline baseline, string observedLuaSha256)
    {
        Baseline = baseline;
        ObservedLuaSha256 = observedLuaSha256;
    }

    internal HubcapImportBaseline Baseline { get; }
    internal string ObservedLuaSha256 { get; }
}

public sealed record HubcapImportBaseline(
    string Source,
    string AppId,
    string GameName,
    HubcapUpstreamMetadata UpstreamMetadata,
    DateTimeOffset? ObservedAtUtc,
    IReadOnlyList<HubcapImportedDepot> ImportedInventory,
    string LuaPath,
    string LuaSha256,
    DateTimeOffset ImportedAtUtc);

public sealed record HubcapUpstreamMetadata(
    long? ManifestSize,
    string? ManifestUpdated,
    string? UploadedDate);

public sealed record HubcapImportedDepot(
    string DepotId,
    string ManifestId,
    string FileName);
