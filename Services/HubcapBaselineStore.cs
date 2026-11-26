using System.Globalization;
using System.IO;
using System.Text.Json;

namespace SteamLuaManager.Services;

public interface IHubcapBaselineStore
{
    Task<IReadOnlyList<HubcapImportBaseline>> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(HubcapImportBaseline baseline, CancellationToken cancellationToken = default);
}

public sealed class HubcapBaselineStore : IHubcapBaselineStore
{
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _stateFilePath;

    public HubcapBaselineStore() : this(GetDefaultPath())
    {
    }

    public HubcapBaselineStore(string stateFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFilePath);
        _stateFilePath = Path.GetFullPath(stateFilePath);
    }

    public async Task<IReadOnlyList<HubcapImportBaseline>> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_stateFilePath))
            return Array.Empty<HubcapImportBaseline>();

        BaselineDocument? document;
        try
        {
            await using var stream = new FileStream(
                _stateFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            document = await JsonSerializer.DeserializeAsync<BaselineDocument>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Hubcap baseline state is corrupt.", ex);
        }

        if (document is null || document.SchemaVersion != CurrentSchemaVersion || document.Imports is null)
            throw new InvalidDataException("Hubcap baseline state has an unsupported or invalid schema.");

        try
        {
            ValidateDocument(document);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Hubcap baseline state contains invalid import data.", ex);
        }

        return document.Imports.ToArray();
    }

    public async Task SaveAsync(HubcapImportBaseline baseline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateBaseline(baseline);

        var imports = (await LoadAsync(cancellationToken))
            .Where(existing => !string.Equals(existing.AppId, baseline.AppId, StringComparison.Ordinal))
            .Append(baseline)
            .ToArray();
        var document = new BaselineDocument(CurrentSchemaVersion, imports);
        ValidateDocument(document);

        var directory = Path.GetDirectoryName(_stateFilePath)
            ?? throw new InvalidOperationException("Hubcap baseline state path has no parent directory.");
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(_stateFilePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, document, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(_stateFilePath))
                File.Replace(tempPath, _stateFilePath, destinationBackupFileName: null);
            else
                File.Move(tempPath, _stateFilePath);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Preserve the original state if temporary cleanup itself is unavailable.
            }
        }
    }

    private static void ValidateDocument(BaselineDocument document)
    {
        if (document.SchemaVersion != CurrentSchemaVersion || document.Imports is null)
            throw new ArgumentException("Invalid Hubcap baseline document.");

        var appIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var baseline in document.Imports)
        {
            if (baseline is null)
                throw new ArgumentException("Hubcap baseline document contains a null import.");
            ValidateBaseline(baseline);
            if (!appIds.Add(baseline.AppId))
                throw new ArgumentException("Hubcap baseline document contains duplicate AppIDs.");
        }
    }

    private static void ValidateBaseline(HubcapImportBaseline baseline)
    {
        if (!string.Equals(baseline.Source, "Hubcap", StringComparison.Ordinal)
            || !IsPositiveDecimal(baseline.AppId)
            || string.IsNullOrWhiteSpace(baseline.GameName)
            || baseline.UpstreamMetadata is null
            || baseline.UpstreamMetadata.ManifestSize < 0
            || (baseline.ObservedAtUtc is { } observedAtUtc && (observedAtUtc == default || !IsUtc(observedAtUtc)))
            || baseline.ImportedAtUtc == default
            || !IsUtc(baseline.ImportedAtUtc)
            || string.IsNullOrWhiteSpace(baseline.LuaPath)
            || !Path.IsPathFullyQualified(baseline.LuaPath)
            || !IsSha256(baseline.LuaSha256)
            || baseline.ImportedInventory is null
            || baseline.ImportedInventory.Count == 0)
            throw new ArgumentException("Hubcap baseline is missing required or valid fields.");

        var depotIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var depot in baseline.ImportedInventory)
        {
            if (depot is null
                || !IsPositiveDecimal(depot.DepotId)
                || !IsPositiveDecimal(depot.ManifestId)
                || !string.Equals(depot.FileName, $"{depot.DepotId}_{depot.ManifestId}.manifest", StringComparison.Ordinal)
                || !depotIds.Add(depot.DepotId))
                throw new ArgumentException("Hubcap baseline contains invalid or duplicate depot inventory.");
        }
    }

    private static bool IsPositiveDecimal(string? value) =>
        !string.IsNullOrEmpty(value)
        && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
        && parsed > 0;

    private static bool IsSha256(string? value) =>
        value is { Length: 64 }
        && value.All(Uri.IsHexDigit);

    private static bool IsUtc(DateTimeOffset value) => value.Offset == TimeSpan.Zero;

    private sealed class BaselineDocument
    {
        public BaselineDocument() { }

        public BaselineDocument(int schemaVersion, IReadOnlyList<HubcapImportBaseline> imports)
        {
            SchemaVersion = schemaVersion;
            Imports = imports.ToList();
        }

        public int SchemaVersion { get; set; }
        public List<HubcapImportBaseline>? Imports { get; set; }
    }

    private static string GetDefaultPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            throw new InvalidOperationException("Local application data path is unavailable.");

        return Path.Combine(localAppData, "FluentSteamLua", "hubcap-import-baselines.json");
    }
}
