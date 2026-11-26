using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamLuaManager.Services;

internal sealed class HubcapCheckStateStore
{
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _statePath;

    public HubcapCheckStateStore(string? statePath)
    {
        _statePath = Path.GetFullPath(statePath ?? GetDefaultPath());
    }

    public FileStream AcquireLease()
    {
        var directory = Path.GetDirectoryName(_statePath)
            ?? throw new InvalidOperationException("Hubcap check state path has no parent directory.");
        Directory.CreateDirectory(directory);
        return new FileStream(
            _statePath + ".lock",
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 1,
            FileOptions.None);
    }

    public async Task<HubcapCheckStateDocument> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_statePath))
            return new HubcapCheckStateDocument { SchemaVersion = CurrentSchemaVersion, Results = new List<HubcapCheckStateEntry>() };

        HubcapCheckStateDocument? document;
        try
        {
            await using var stream = new FileStream(
                _statePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            document = await JsonSerializer.DeserializeAsync<HubcapCheckStateDocument>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Hubcap package-check state is corrupt.", ex);
        }

        if (document is null)
            throw new InvalidDataException("Hubcap package-check state is empty.");
        Validate(document);
        return document;
    }

    public async Task SaveAsync(HubcapCheckStateDocument document)
    {
        Validate(document);
        var directory = Path.GetDirectoryName(_statePath)
            ?? throw new InvalidOperationException("Hubcap check state path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_statePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions);
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(_statePath))
                File.Replace(temporaryPath, _statePath, destinationBackupFileName: null);
            else
                File.Move(temporaryPath, _statePath);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch
            {
                // Preserve the previous state if temporary-file cleanup is unavailable.
            }
        }
    }

    private static void Validate(HubcapCheckStateDocument document)
    {
        if (document.SchemaVersion != CurrentSchemaVersion
            || document.Results is null
            || (document.LastNetworkRunStartedAtUtc is { } startedAt && !IsUtc(startedAt))
            || (document.LastManualRunStartedAtUtc is { } manualStartedAt && !IsUtc(manualStartedAt))
            || (document.RateLimitUntilUtc is { } rateUntil && !IsUtc(rateUntil))
            || (document.AuthenticationDeniedCredentialIdentity is { } deniedIdentity && !IsDigest(deniedIdentity)))
            throw new InvalidDataException("Hubcap package-check state has an unsupported or invalid schema.");

        var appIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in document.Results)
        {
            if (result is null
                || !IsPositiveDecimal(result.AppId)
                || string.IsNullOrWhiteSpace(result.GameName)
                || !IsDigest(result.BaselineIdentity)
                || !IsDigest(result.CredentialIdentity)
                || !Enum.IsDefined(result.Kind)
                || (result.Kind == HubcapPackageChangeKind.Changed) != (result.Differences != HubcapPackageDifference.None)
                || (result.Differences & ~(HubcapPackageDifference.Metadata
                    | HubcapPackageDifference.ManifestIds
                    | HubcapPackageDifference.DepotsAdded
                    | HubcapPackageDifference.DepotsRemoved)) != 0
                || result.CheckedAtUtc == default
                || !IsUtc(result.CheckedAtUtc)
                || !appIds.Add(result.AppId))
                throw new InvalidDataException("Hubcap package-check state contains an invalid result.");
        }
    }

    private static bool IsPositiveDecimal(string? value) =>
        !string.IsNullOrEmpty(value)
        && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
        && parsed > 0;

    private static bool IsDigest(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool IsUtc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;

    private static string GetDefaultPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            throw new InvalidOperationException("Local application data path is unavailable.");
        return Path.Combine(localAppData, "FluentSteamLua", "hubcap-package-checks.json");
    }
}

internal sealed class HubcapCheckStateDocument
{
    public int SchemaVersion { get; set; }
    [JsonRequired]
    public DateTimeOffset? LastNetworkRunStartedAtUtc { get; set; }
    public DateTimeOffset? LastManualRunStartedAtUtc { get; set; }
    [JsonRequired]
    public DateTimeOffset? RateLimitUntilUtc { get; set; }
    [JsonRequired]
    public string? AuthenticationDeniedCredentialIdentity { get; set; }
    public List<HubcapCheckStateEntry>? Results { get; set; }
}

internal sealed class HubcapCheckStateEntry
{
    public string AppId { get; set; } = string.Empty;
    public string GameName { get; set; } = string.Empty;
    public string BaselineIdentity { get; set; } = string.Empty;
    public string CredentialIdentity { get; set; } = string.Empty;
    [JsonRequired]
    public HubcapPackageChangeKind Kind { get; set; }
    [JsonRequired]
    public HubcapPackageDifference Differences { get; set; }
    public DateTimeOffset CheckedAtUtc { get; set; }
}
