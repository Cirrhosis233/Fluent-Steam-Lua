using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace SteamLuaManager.Services;

public interface IHubcapPackageImporter
{
    Task<HubcapPackageImportResult> ImportAsync(
        string archivePath,
        HubcapCatalogGame game,
        CancellationToken cancellationToken = default);

    Task<(HubcapPreparedUpdate? Update, HubcapPackageImportResult? Failure)> PrepareUpdateAsync(
        string appId,
        Func<string, CancellationToken, Task<bool>> confirmBackupAndReplaceAsync,
        CancellationToken cancellationToken = default);

    Task<HubcapPackageImportResult> ImportUpdateAsync(
        string archivePath,
        HubcapCatalogGame game,
        HubcapPreparedUpdate update,
        CancellationToken cancellationToken = default);
}

public sealed class HubcapPackageImporter : IHubcapPackageImporter
{
    private static readonly Regex ManifestPinPattern = new(
        @"^\s*setManifestid\(\s*(?<depot>[0-9]+)\s*,\s*""(?<manifest>[0-9]+)""(?:\s*,\s*[0-9]+)?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AppIdPattern = new(
        @"^\s*addappid\(\s*(?<appId>[0-9]+)\s*\)\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex KeyedAppIdPattern = new(
        @"^\s*addappid\(\s*(?<appId>[0-9]+)\s*,\s*1\s*,\s*""(?:\\.|[^""\\])*""\s*\)\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ManifestFilePattern = new(
        @"^(?<depot>[1-9][0-9]*)_(?<manifest>[1-9][0-9]*)\.manifest$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly byte[] ManifestMagic = [0xD0, 0x17, 0xF6, 0x71];
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IArchiveImportService _archiveImportService;
    private readonly ISteamPathService _steamPathService;
    private readonly IHubcapBaselineStore _baselineStore;
    private readonly string _recoveryRootDirectory;

    public HubcapPackageImporter(
        IArchiveImportService archiveImportService,
        ISteamPathService steamPathService,
        IHubcapBaselineStore baselineStore)
        : this(archiveImportService, steamPathService, baselineStore, GetDefaultRecoveryDirectory())
    {
    }

    public HubcapPackageImporter(
        IArchiveImportService archiveImportService,
        ISteamPathService steamPathService,
        IHubcapBaselineStore baselineStore,
        string recoveryRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(archiveImportService);
        ArgumentNullException.ThrowIfNull(steamPathService);
        ArgumentNullException.ThrowIfNull(baselineStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(recoveryRootDirectory);
        _archiveImportService = archiveImportService;
        _steamPathService = steamPathService;
        _baselineStore = baselineStore;
        _recoveryRootDirectory = Path.GetFullPath(recoveryRootDirectory);
    }

    public async Task<(HubcapPreparedUpdate? Update, HubcapPackageImportResult? Failure)> PrepareUpdateAsync(
        string appId,
        Func<string, CancellationToken, Task<bool>> confirmBackupAndReplaceAsync,
        CancellationToken cancellationToken = default)
    {
        if (!IsPositiveDecimal(appId) || confirmBackupAndReplaceAsync is null)
            return (null, Result(HubcapPackageImportStatus.UpdateTargetUnavailable));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var baselines = await _baselineStore.LoadAsync(cancellationToken);
            var baseline = baselines.SingleOrDefault(item => string.Equals(item.AppId, appId, StringComparison.Ordinal));
            var targetPath = ResolveCanonicalLuaPath(appId);
            if (baseline is null
                || !string.Equals(baseline.Source, "Hubcap", StringComparison.Ordinal)
                || !CanonicalPathEquals(baseline.LuaPath, targetPath)
                || !File.Exists(targetPath)
                || IsReparsePoint(targetPath))
                return (null, Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [targetPath]));

            string observedHash;
            await using (var currentLua = new FileStream(
                targetPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                observedHash = await ComputeSha256Async(currentLua, cancellationToken);
            }
            if (!string.Equals(observedHash, baseline.LuaSha256, StringComparison.OrdinalIgnoreCase))
            {
                bool confirmed;
                try
                {
                    confirmed = await confirmBackupAndReplaceAsync(targetPath, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    return (null, Result(HubcapPackageImportStatus.Cancelled, failed: [targetPath]));
                }
                catch
                {
                    return (null, Result(HubcapPackageImportStatus.LocalLuaChanged, failed: [targetPath]));
                }

                if (!confirmed)
                    return (null, Result(HubcapPackageImportStatus.Cancelled));
            }

            return (new HubcapPreparedUpdate(baseline, observedHash), null);
        }
        catch (OperationCanceledException)
        {
            return (null, Result(HubcapPackageImportStatus.Cancelled));
        }
        catch
        {
            return (null, Result(HubcapPackageImportStatus.UpdateTargetUnavailable));
        }
    }

    public async Task<HubcapPackageImportResult> ImportUpdateAsync(
        string archivePath,
        HubcapCatalogGame game,
        HubcapPreparedUpdate update,
        CancellationToken cancellationToken = default)
    {
        if (game is null || update is null
            || !IsPositiveDecimal(game.AppId)
            || !string.Equals(game.AppId, update.Baseline.AppId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(game.Name)
            || game.ManifestSize < 0)
            return Result(HubcapPackageImportStatus.InvalidPackage);

        var stageDirectory = Path.Combine(Path.GetTempPath(), "FluentSteamLua", "hubcap-stage-" + Guid.NewGuid().ToString("N"));
        ArchiveImportStage? stage = null;
        IReadOnlyList<PackageFile> packageFiles = Array.Empty<PackageFile>();
        IReadOnlyList<ResolvedPackageFile> resolvedDestinations = Array.Empty<ResolvedPackageFile>();
        var appliedFiles = new List<string>();
        var failedFiles = new List<string>();
        string? luaBackupPath = null;
        string? luaSnapshotPath = null;
        var preserveStage = false;
        var applicationStarted = false;
        FileStream? targetLua = null;
        var targetLuaPackage = (ResolvedPackageFile?)null;


        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            HubcapImportBaseline? baseline;
            try
            {
                baseline = await LoadCurrentUpdateBaselineAsync(update.Baseline, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [update.Baseline.LuaPath]);
            }
            if (baseline is null)
                return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [update.Baseline.LuaPath]);

            string expectedLuaPath;
            try
            {
                expectedLuaPath = ResolveCanonicalLuaPath(game.AppId);
            }
            catch
            {
                return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [update.Baseline.LuaPath]);
            }
            if (!CanonicalPathEquals(baseline.LuaPath, expectedLuaPath))
                return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [expectedLuaPath]);

            stage = await _archiveImportService.ExtractToStageAsync(archivePath, stageDirectory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            packageFiles = await ValidatePackageAsync(stage, game.AppId, cancellationToken);
            var destinationResolution = ResolveDestinations(packageFiles);
            if (destinationResolution.FailedFiles.Count > 0)
                return Result(HubcapPackageImportStatus.ApplyFailed, failed: destinationResolution.FailedFiles);

            var destinations = destinationResolution.Files;
            resolvedDestinations = destinations;
            targetLuaPackage = destinations.SingleOrDefault(file =>
                string.Equals(Path.GetExtension(file.PackageFile.StagedFile.FileName), ".lua", StringComparison.OrdinalIgnoreCase));
            if (targetLuaPackage is null || !CanonicalPathEquals(targetLuaPackage.DestinationPath, expectedLuaPath)
                || !File.Exists(expectedLuaPath) || Directory.Exists(expectedLuaPath) || IsReparsePoint(expectedLuaPath))
                return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [expectedLuaPath]);

            var manifestsToWrite = new List<ResolvedPackageFile>();
            var conflicts = new List<string>();
            foreach (var file in destinations.Where(file =>
                         string.Equals(Path.GetExtension(file.PackageFile.StagedFile.FileName), ".manifest", StringComparison.OrdinalIgnoreCase)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(file.DestinationPath))
                {
                    conflicts.Add(file.DestinationPath);
                    continue;
                }

                if (!File.Exists(file.DestinationPath))
                {
                    manifestsToWrite.Add(file);
                    continue;
                }

                try
                {
                    var existing = new FileInfo(file.DestinationPath);
                    var existingHash = await ComputeSha256Async(file.DestinationPath, cancellationToken);
                    if (existing.Length == file.PackageFile.StagedFile.Length
                        && string.Equals(existingHash, file.PackageFile.Sha256, StringComparison.Ordinal))
                    {
                        // Existing byte-identical manifests are reused without opening them for writing.
                    }
                    else
                        conflicts.Add(file.DestinationPath);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    conflicts.Add(file.DestinationPath);
                }
            }

            if (conflicts.Count > 0)
                return Result(HubcapPackageImportStatus.Collision, conflicts: conflicts);
            try
            {
                if (IsReparsePoint(expectedLuaPath))
                    return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [expectedLuaPath]);
                var lockedHandle = new FileStream(
                    expectedLuaPath,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 81920,
                    FileOptions.Asynchronous | FileOptions.WriteThrough | FileOptions.SequentialScan);
                targetLua = lockedHandle;
                if (!HasExactlyOneHardLink(lockedHandle.SafeFileHandle))
                    return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [expectedLuaPath]);
            }
            catch
            {
                return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [expectedLuaPath]);
            }

            var lockedLua = targetLua ?? throw new IOException("The target Lua handle was not opened.");
            string observedHash;
            try
            {
                observedHash = await ComputeSha256Async(lockedLua, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return Result(HubcapPackageImportStatus.Cancelled, failed: [expectedLuaPath]);
            }
            catch
            {
                return Result(HubcapPackageImportStatus.UpdateTargetUnavailable, failed: [expectedLuaPath]);
            }
            if (!string.Equals(observedHash, update.ObservedLuaSha256, StringComparison.OrdinalIgnoreCase))
                return Result(HubcapPackageImportStatus.LocalLuaChanged, failed: [expectedLuaPath]);

            var editedLua = !string.Equals(observedHash, baseline.LuaSha256, StringComparison.OrdinalIgnoreCase);
            luaSnapshotPath = Path.Combine(stageDirectory, "prior-lua-original.bytes");
            try
            {
                await WriteDurableCopyAsync(lockedLua, luaSnapshotPath, cancellationToken);
                lockedLua.Position = 0;
            }
            catch (OperationCanceledException)
            {
                return Result(HubcapPackageImportStatus.Cancelled, failed: [expectedLuaPath]);
            }
            catch
            {
                return Result(editedLua ? HubcapPackageImportStatus.BackupFailed : HubcapPackageImportStatus.ApplyFailed,
                    failed: [expectedLuaPath]);
            }

            if (editedLua)
            {
                try
                {
                    luaBackupPath = await CreateDurableLuaBackupAsync(luaSnapshotPath, game.AppId, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return Result(HubcapPackageImportStatus.Cancelled, failed: [expectedLuaPath]);
                }
                catch
                {
                    return Result(HubcapPackageImportStatus.BackupFailed, failed: [expectedLuaPath]);
                }
            }

            applicationStarted = true;
            Directory.CreateDirectory(destinationResolution.DepotCacheDirectory!);
            foreach (var file in manifestsToWrite)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await WriteAndVerifyAsync(file, cancellationToken);
                    appliedFiles.Add(file.DestinationPath);
                }
                catch (Exception exception)
                {
                    var status = exception is OperationCanceledException
                        ? HubcapPackageImportStatus.Cancelled
                        : HubcapPackageImportStatus.ApplyFailed;
                    var failure = await PreserveUpdateFailureAsync(
                        status,
                        stageDirectory,
                        packageFiles,
                        destinations,
                        appliedFiles,
                        failedFiles,
                        file.DestinationPath,
                        expectedLuaPath,
                        luaSnapshotPath,
                        luaBackupPath,
                        lockedLua,
                        restoreLua: false);
                    preserveStage = IsStageDirectory(failure.RecoveryDirectory!, stageDirectory);
                    return failure;
                }
            }

            var failingPath = expectedLuaPath;
            try
            {
                await WriteUpdateLuaAndVerifyAsync(lockedLua, targetLuaPackage, cancellationToken);
                appliedFiles.Add(expectedLuaPath);
                foreach (var manifest in destinations.Where(file =>
                             string.Equals(Path.GetExtension(file.PackageFile.StagedFile.FileName), ".manifest", StringComparison.OrdinalIgnoreCase)))
                {
                    failingPath = manifest.DestinationPath;
                    await VerifyAppliedAsync(manifest, cancellationToken);
                }

                var newBaseline = CreateBaseline(game, destinations);
                failingPath = "Hubcap baseline persistence";
                await _baselineStore.SaveAsync(newBaseline, cancellationToken);
                return Result(HubcapPackageImportStatus.Success, appliedFiles, baseline: newBaseline, luaBackupPath: luaBackupPath);
            }
            catch (Exception exception)
            {
                var status = exception is OperationCanceledException
                    ? HubcapPackageImportStatus.Cancelled
                    : string.Equals(failingPath, "Hubcap baseline persistence", StringComparison.Ordinal)
                        ? HubcapPackageImportStatus.BaselineFailed
                        : HubcapPackageImportStatus.ApplyFailed;
                var failure = await PreserveUpdateFailureAsync(
                    status,
                    stageDirectory,
                    packageFiles,
                    destinations,
                    appliedFiles,
                    failedFiles,
                    failingPath,
                    expectedLuaPath,
                    luaSnapshotPath,
                    luaBackupPath,
                    lockedLua,
                    restoreLua: true);
                preserveStage = IsStageDirectory(failure.RecoveryDirectory!, stageDirectory);
                return failure;
            }
        }
        catch (PackageValidationException)
        {
            return Result(HubcapPackageImportStatus.InvalidPackage);
        }
        catch (Exception exception)
        {
            if (!applicationStarted)
            {
                if (exception is OperationCanceledException)
                    return Result(HubcapPackageImportStatus.Cancelled);
                return Result(HubcapPackageImportStatus.InvalidPackage);
            }

            failedFiles.AddRange(resolvedDestinations.Select(file => file.DestinationPath));
            var status = exception is OperationCanceledException
                ? HubcapPackageImportStatus.Cancelled
                : HubcapPackageImportStatus.ApplyFailed;
            var failure = await PreserveUpdateFailureAsync(
                status,
                stageDirectory,
                packageFiles,
                resolvedDestinations,
                appliedFiles,
                failedFiles,
                failedPath: null,
                targetLuaPath: update.Baseline.LuaPath,
                luaSnapshotPath: luaSnapshotPath,
                luaBackupPath: luaBackupPath,
                targetLua: targetLua,
                restoreLua: false);
            preserveStage = IsStageDirectory(failure.RecoveryDirectory!, stageDirectory);
            return failure;
        }
        finally
        {
            if (targetLua is not null)
                await targetLua.DisposeAsync();

            if (!preserveStage && Directory.Exists(stageDirectory))
            {
                try { Directory.Delete(stageDirectory, recursive: true); } catch { }
            }
            var stageParent = Path.GetDirectoryName(stageDirectory);
            if (!preserveStage && !string.IsNullOrEmpty(stageParent) && Directory.Exists(stageParent))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(stageParent).Any())
                        Directory.Delete(stageParent);
                }
                catch { }
            }
        }
    }

    public async Task<HubcapPackageImportResult> ImportAsync(
        string archivePath,
        HubcapCatalogGame game,
        CancellationToken cancellationToken = default)
    {
        if (game is null || !IsPositiveDecimal(game.AppId) || string.IsNullOrWhiteSpace(game.Name) || game.ManifestSize < 0)
            return Result(HubcapPackageImportStatus.InvalidPackage);

        var stageDirectory = Path.Combine(Path.GetTempPath(), "FluentSteamLua", "hubcap-stage-" + Guid.NewGuid().ToString("N"));
        ArchiveImportStage? stage = null;
        IReadOnlyList<PackageFile> packageFiles = Array.Empty<PackageFile>();
        IReadOnlyList<ResolvedPackageFile> resolvedDestinations = Array.Empty<ResolvedPackageFile>();
        var appliedFiles = new List<string>();
        var failedFiles = new List<string>();
        string? recoveryDirectory = null;
        var preserveStage = false;
        var applicationStarted = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            stage = await _archiveImportService.ExtractToStageAsync(archivePath, stageDirectory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            packageFiles = await ValidatePackageAsync(stage, game.AppId, cancellationToken);

            var destinationResolution = ResolveDestinations(packageFiles);
            if (destinationResolution.FailedFiles.Count > 0)
                return Result(HubcapPackageImportStatus.ApplyFailed, failed: destinationResolution.FailedFiles);

            var destinations = destinationResolution.Files;
            resolvedDestinations = destinations;
            var conflicts = destinations
                .Where(file => File.Exists(file.DestinationPath) || Directory.Exists(file.DestinationPath))
                .Select(file => file.DestinationPath)
                .ToArray();
            if (conflicts.Length > 0)
                return Result(HubcapPackageImportStatus.Collision, conflicts: conflicts);

            cancellationToken.ThrowIfCancellationRequested();
            applicationStarted = true;
            Directory.CreateDirectory(destinationResolution.DepotCacheDirectory!);

            foreach (var file in destinations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await WriteAndVerifyAsync(file, cancellationToken);
                    appliedFiles.Add(file.DestinationPath);
                }
                catch (OperationCanceledException)
                {
                    failedFiles.Add(file.DestinationPath);
                    recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, destinations, appliedFiles, failedFiles);
                    preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
                    return Result(HubcapPackageImportStatus.Cancelled, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
                }
                catch
                {
                    failedFiles.Add(file.DestinationPath);
                    recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, destinations, appliedFiles, failedFiles);
                    preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
                    return Result(HubcapPackageImportStatus.ApplyFailed, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
                }
            }

            foreach (var file in destinations)
            {
                try
                {
                    await VerifyAppliedAsync(file, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    failedFiles.Add(file.DestinationPath);
                    recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, destinations, appliedFiles, failedFiles);
                    preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
                    return Result(HubcapPackageImportStatus.Cancelled, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
                }
                catch
                {
                    failedFiles.Add(file.DestinationPath);
                    recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, destinations, appliedFiles, failedFiles);
                    preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
                    return Result(HubcapPackageImportStatus.ApplyFailed, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
                }
            }

            var baseline = CreateBaseline(game, destinations);
            try
            {
                await _baselineStore.SaveAsync(baseline, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                failedFiles.Add("Hubcap baseline persistence");
                recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, destinations, appliedFiles, failedFiles);
                preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
                return Result(HubcapPackageImportStatus.Cancelled, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
            }
            catch
            {
                failedFiles.Add("Hubcap baseline persistence");
                recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, destinations, appliedFiles, failedFiles);
                preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
                return Result(HubcapPackageImportStatus.BaselineFailed, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
            }

            return Result(HubcapPackageImportStatus.Success, appliedFiles, baseline: baseline);
        }
        catch (OperationCanceledException)
        {
            if (!applicationStarted)
                return Result(HubcapPackageImportStatus.Cancelled);

            if (packageFiles.Count > 0)
            {
                failedFiles.AddRange(resolvedDestinations.Count > 0
                    ? resolvedDestinations.Select(file => file.DestinationPath)
                    : packageFiles.Select(file => file.StagedFile.FullPath));
                recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, resolvedDestinations, appliedFiles, failedFiles);
                preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
            }
            return Result(HubcapPackageImportStatus.Cancelled, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
        }
        catch (PackageValidationException)
        {
            return Result(HubcapPackageImportStatus.InvalidPackage);
        }
        catch
        {
            if (!applicationStarted)
                return Result(HubcapPackageImportStatus.InvalidPackage);

            if (packageFiles.Count > 0)
            {
                failedFiles.AddRange(resolvedDestinations.Count > 0
                    ? resolvedDestinations.Select(file => file.DestinationPath)
                    : packageFiles.Select(file => file.StagedFile.FullPath));
                recoveryDirectory = await PreserveRecoveryAsync(stageDirectory, packageFiles, resolvedDestinations, appliedFiles, failedFiles);
                preserveStage = string.Equals(recoveryDirectory, stageDirectory, StringComparison.OrdinalIgnoreCase);
            }
            return Result(HubcapPackageImportStatus.ApplyFailed, appliedFiles, failedFiles, recoveryDirectory: recoveryDirectory);
        }
        finally
        {
            if (!preserveStage && Directory.Exists(stageDirectory))
            {
                try { Directory.Delete(stageDirectory, recursive: true); } catch { }
            }
            var stageParent = Path.GetDirectoryName(stageDirectory);
            if (!preserveStage && !string.IsNullOrEmpty(stageParent) && Directory.Exists(stageParent))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(stageParent).Any())
                        Directory.Delete(stageParent);
                }
                catch { }
            }
        }
    }

    private static async Task<IReadOnlyList<PackageFile>> ValidatePackageAsync(
        ArchiveImportStage stage,
        string appId,
        CancellationToken cancellationToken)
    {
        if (stage is null || stage.Files is null || stage.SkippedFiles is null || stage.SkippedFiles.Count > 0
            || stage.Files.Any(file => file is null || string.IsNullOrWhiteSpace(file.FileName) || string.IsNullOrWhiteSpace(file.FullPath)))
            throw new PackageValidationException();

        var luaFiles = stage.Files.Where(file => string.Equals(Path.GetExtension(file.FileName), ".lua", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (luaFiles.Length != 1 || !string.Equals(luaFiles[0].FileName, appId + ".lua", StringComparison.Ordinal))
            throw new PackageValidationException();
        if (stage.Files.Any(file => string.Equals(Path.GetExtension(file.FileName), ".bin", StringComparison.OrdinalIgnoreCase)))
            throw new PackageValidationException();

        var pins = await ReadLuaMetadataAsync(luaFiles[0].FullPath, appId, cancellationToken);
        if (pins.Count == 0)
            throw new PackageValidationException();

        var manifestFiles = new Dictionary<string, ArchiveStagedFile>(StringComparer.Ordinal);
        foreach (var file in stage.Files.Where(file => string.Equals(Path.GetExtension(file.FileName), ".manifest", StringComparison.OrdinalIgnoreCase)))
        {
            var match = ManifestFilePattern.Match(file.FileName);
            if (!match.Success
                || !pins.TryGetValue(match.Groups["depot"].Value, out var expectedManifestId)
                || !string.Equals(match.Groups["manifest"].Value, expectedManifestId, StringComparison.Ordinal)
                || !manifestFiles.TryAdd(file.FileName, file))
                throw new PackageValidationException();

            await ValidateManifestAsync(file, cancellationToken);
        }

        if (manifestFiles.Count != pins.Count)
            throw new PackageValidationException();
        foreach (var pin in pins)
        {
            var filename = $"{pin.Key}_{pin.Value}.manifest";
            if (!manifestFiles.ContainsKey(filename))
                throw new PackageValidationException();
        }

        var validated = new List<PackageFile>(stage.Files.Count);
        foreach (var file in stage.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(file.FullPath);
            if (!info.Exists || info.Length <= 0 || info.Length != file.Length)
                throw new PackageValidationException();
            var hash = await ComputeSha256Async(file.FullPath, cancellationToken);
            validated.Add(new PackageFile(file, hash));
        }

        return validated;
    }

    private static async Task<Dictionary<string, string>> ReadLuaMetadataAsync(
        string luaPath,
        string expectedAppId,
        CancellationToken cancellationToken)
    {
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        var activeAppIds = new List<string>();
        string? longCommentEnd = null;
        string? longStringEnd = null;
        try
        {
            using var reader = new StreamReader(luaPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!StripLuaCommentsAndLongStrings(line, ref longCommentEnd, ref longStringEnd, out var code))
                    throw new PackageValidationException();

                var appIdMatch = AppIdPattern.Match(code);
                if (!appIdMatch.Success)
                    appIdMatch = KeyedAppIdPattern.Match(code);
                if (appIdMatch.Success)
                    activeAppIds.Add(appIdMatch.Groups["appId"].Value);

                var pinMatch = ManifestPinPattern.Match(code);
                if (!pinMatch.Success)
                    continue;

                var depotId = pinMatch.Groups["depot"].Value;
                var manifestId = pinMatch.Groups["manifest"].Value;
                if (!IsPositiveDecimal(depotId) || !IsPositiveDecimal(manifestId) || !pins.TryAdd(depotId, manifestId))
                    throw new PackageValidationException();
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw new PackageValidationException(ex);
        }

        if (longCommentEnd is not null || longStringEnd is not null
            || activeAppIds.Count == 0
            || !string.Equals(activeAppIds[0], expectedAppId, StringComparison.Ordinal)
            || activeAppIds.Count(appId => string.Equals(appId, expectedAppId, StringComparison.Ordinal)) != 1
            || pins.Count == 0)
            throw new PackageValidationException();

        return pins;
    }

    private static bool StripLuaCommentsAndLongStrings(
        string line,
        ref string? longCommentEnd,
        ref string? longStringEnd,
        out string code)
    {
        var characters = line.ToCharArray();
        var index = 0;
        while (index < line.Length)
        {
            var activeLongEnd = longCommentEnd ?? longStringEnd;
            if (activeLongEnd is not null)
            {
                var closeIndex = line.IndexOf(activeLongEnd, index, StringComparison.Ordinal);
                var blockEnd = closeIndex < 0 ? line.Length : closeIndex + activeLongEnd.Length;
                Array.Fill(characters, ' ', index, blockEnd - index);
                index = blockEnd;
                if (closeIndex < 0)
                    break;
                if (longCommentEnd is not null)
                    longCommentEnd = null;
                else
                    longStringEnd = null;
                continue;
            }

            if (line[index] is '\'' or '"')
            {
                var stringEnd = FindQuotedStringEnd(line, index);
                if (stringEnd < 0)
                {
                    code = string.Empty;
                    return false;
                }
                index = stringEnd;
                continue;
            }

            if (line[index] == '-' && index + 1 < line.Length && line[index + 1] == '-')
            {
                if (TryGetLongBracket(line, index + 2, out var commentEnd, out var openingLength))
                {
                    longCommentEnd = commentEnd;
                    var commentStart = index + 2;
                    Array.Fill(characters, ' ', index, commentStart + openingLength - index);
                    index = commentStart + openingLength;
                    continue;
                }

                Array.Fill(characters, ' ', index, line.Length - index);
                break;
            }

            if (line[index] == '[' && TryGetLongBracket(line, index, out var longStringClosingDelimiter, out var longOpeningLength))
            {
                longStringEnd = longStringClosingDelimiter;
                Array.Fill(characters, ' ', index, longOpeningLength);
                index += longOpeningLength;
                continue;
            }

            index++;
        }

        code = new string(characters);
        return true;
    }

    private static int FindQuotedStringEnd(string line, int startIndex)
    {
        var quote = line[startIndex];
        var index = startIndex + 1;
        while (index < line.Length)
        {
            if (line[index] == '\\')
            {
                if (index + 1 >= line.Length)
                    return -1;
                index += 2;
                continue;
            }
            if (line[index] == quote)
                return index + 1;
            index++;
        }
        return -1;
    }

    private static bool TryGetLongBracket(string text, int startIndex, out string closingDelimiter, out int openingLength)
    {
        closingDelimiter = string.Empty;
        openingLength = 0;
        if (startIndex < 0 || startIndex >= text.Length || text[startIndex] != '[')
            return false;

        var index = startIndex + 1;
        while (index < text.Length && text[index] == '=')
            index++;
        if (index >= text.Length || text[index] != '[')
            return false;

        var equalsCount = index - startIndex - 1;
        closingDelimiter = "]" + new string('=', equalsCount) + "]";
        openingLength = index - startIndex + 1;
        return true;
    }

    private static async Task ValidateManifestAsync(ArchiveStagedFile file, CancellationToken cancellationToken)
    {
        if (file.Length < ManifestMagic.Length)
            throw new PackageValidationException();

        var header = new byte[ManifestMagic.Length];
        await using var stream = new FileStream(
            file.FullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: ManifestMagic.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var read = await stream.ReadAsync(header, cancellationToken);
        if (read != header.Length || !header.AsSpan().SequenceEqual(ManifestMagic))
            throw new PackageValidationException();
    }

    private (IReadOnlyList<ResolvedPackageFile> Files, string? DepotCacheDirectory, IReadOnlyList<string> FailedFiles) ResolveDestinations(
        IReadOnlyList<PackageFile> packageFiles)
    {
        string? luaFolder;
        string? steamRoot;
        try
        {
            luaFolder = _steamPathService.GetLuaFolder();
            steamRoot = _steamPathService.DetectSteamPath();
        }
        catch
        {
            return (Array.Empty<ResolvedPackageFile>(), null, packageFiles.Select(file => file.StagedFile.FileName).ToArray());
        }

        if (string.IsNullOrWhiteSpace(luaFolder) || !Directory.Exists(luaFolder)
            || string.IsNullOrWhiteSpace(steamRoot) || !Directory.Exists(steamRoot))
            return (Array.Empty<ResolvedPackageFile>(), null, packageFiles.Select(file => file.StagedFile.FileName).ToArray());

        try
        {
            luaFolder = Path.GetFullPath(luaFolder);
            steamRoot = Path.GetFullPath(steamRoot);
            var depotCache = Path.Combine(steamRoot, "depotcache");
            if (File.Exists(depotCache))
                return (Array.Empty<ResolvedPackageFile>(), null, packageFiles.Select(file => file.StagedFile.FileName).ToArray());

            var resolved = packageFiles.Select(file => new ResolvedPackageFile(
                    file,
                    Path.Combine(string.Equals(Path.GetExtension(file.StagedFile.FileName), ".lua", StringComparison.OrdinalIgnoreCase) ? luaFolder : depotCache,
                        file.StagedFile.FileName)))
                .OrderBy(file => string.Equals(Path.GetExtension(file.PackageFile.StagedFile.FileName), ".lua", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(file => file.PackageFile.StagedFile.FileName, StringComparer.Ordinal)
                .ToArray();
            return (resolved, depotCache, Array.Empty<string>());
        }
        catch
        {
            return (Array.Empty<ResolvedPackageFile>(), null, packageFiles.Select(file => file.StagedFile.FileName).ToArray());
        }
    }

    private static async Task WriteAndVerifyAsync(ResolvedPackageFile file, CancellationToken cancellationToken)
    {
        await using (var source = new FileStream(
            file.PackageFile.StagedFile.FullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var destination = new FileStream(
            file.DestinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await source.CopyToAsync(destination, cancellationToken);
            await destination.FlushAsync(cancellationToken);
            destination.Flush(flushToDisk: true);
        }

        await VerifyAppliedAsync(file, cancellationToken);
    }

    private static async Task VerifyAppliedAsync(ResolvedPackageFile file, CancellationToken cancellationToken)
    {
        var actual = new FileInfo(file.DestinationPath);
        if (!actual.Exists || actual.Length != file.PackageFile.StagedFile.Length)
            throw new IOException("Applied package file failed length verification.");
        var actualHash = await ComputeSha256Async(file.DestinationPath, cancellationToken);
        if (!string.Equals(actualHash, file.PackageFile.Sha256, StringComparison.Ordinal))
            throw new IOException("Applied package file failed byte verification.");
    }

    private async Task<HubcapPackageImportResult> PreserveUpdateFailureAsync(
        HubcapPackageImportStatus status,
        string stageDirectory,
        IReadOnlyList<PackageFile> packageFiles,
        IReadOnlyList<ResolvedPackageFile> destinations,
        List<string> appliedFiles,
        List<string> failedFiles,
        string? failedPath,
        string targetLuaPath,
        string? luaSnapshotPath,
        string? luaBackupPath,
        FileStream? targetLua,
        bool restoreLua)
    {
        if (!string.IsNullOrWhiteSpace(failedPath))
            failedFiles.Add(failedPath);

        if (restoreLua && targetLua is not null && luaSnapshotPath is not null)
        {
            if (await TryRestoreLuaAsync(targetLua, luaSnapshotPath))
                appliedFiles.Remove(targetLuaPath);
            else if (!failedFiles.Contains(targetLuaPath, StringComparer.OrdinalIgnoreCase))
                failedFiles.Add(targetLuaPath);
        }

        var updateRecovery = luaSnapshotPath is null
            ? null
            : new UpdateRecoveryInfo(targetLuaPath, luaSnapshotPath, luaBackupPath);
        var recoveryDirectory = await PreserveRecoveryAsync(
            stageDirectory,
            packageFiles,
            destinations,
            appliedFiles,
            failedFiles,
            updateRecovery);
        return Result(
            status,
            appliedFiles,
            failedFiles,
            recoveryDirectory: recoveryDirectory,
            luaBackupPath: luaBackupPath);
    }

    private async Task<string> PreserveRecoveryAsync(
        string stageDirectory,
        IReadOnlyList<PackageFile> packageFiles,
        IReadOnlyList<ResolvedPackageFile> destinations,
        IReadOnlyList<string> appliedFiles,
        IReadOnlyList<string> failedFiles,
        UpdateRecoveryInfo? updateRecovery = null)
    {
        string? recoveryDirectory = null;
        try
        {
            Directory.CreateDirectory(_recoveryRootDirectory);
            recoveryDirectory = Path.Combine(_recoveryRootDirectory, DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            var stagedDirectory = Path.Combine(recoveryDirectory, "staged");
            Directory.CreateDirectory(stagedDirectory);
            foreach (var file in packageFiles)
                File.Copy(file.StagedFile.FullPath, Path.Combine(stagedDirectory, file.StagedFile.FileName), overwrite: false);

            if (updateRecovery is not null)
                await WriteUpdateRecoveryAsync(recoveryDirectory, updateRecovery);

            await WriteDurableJsonAsync(Path.Combine(recoveryDirectory, "recovery.json"), CreateRecoveryJournal(packageFiles, destinations, appliedFiles, failedFiles));
            return recoveryDirectory;
        }
        catch
        {
            try
            {
                if (!Directory.Exists(stageDirectory))
                    return recoveryDirectory ?? stageDirectory;
                await WriteDurableJsonAsync(Path.Combine(stageDirectory, "recovery.json"), CreateRecoveryJournal(packageFiles, destinations, appliedFiles, failedFiles));
                if (updateRecovery is not null)
                    await WriteUpdateRecoveryAsync(stageDirectory, updateRecovery);
            }
            catch
            {
                // Keep the original staged package and any prior-Lua snapshot when recovery storage is unavailable.
            }
            return stageDirectory;
        }
    }

    private static RecoveryJournal CreateRecoveryJournal(
        IReadOnlyList<PackageFile> packageFiles,
        IReadOnlyList<ResolvedPackageFile> destinations,
        IReadOnlyList<string> appliedFiles,
        IReadOnlyList<string> failedFiles)
    {
        var targetPaths = destinations.ToDictionary(file => file.PackageFile.StagedFile.FileName, file => file.DestinationPath, StringComparer.Ordinal);
        return new RecoveryJournal(
            SchemaVersion: 1,
            Source: "Hubcap",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            ExpectedFiles: packageFiles.Select(file => new RecoveryFile(
                file.StagedFile.FileName,
                targetPaths.TryGetValue(file.StagedFile.FileName, out var path) ? path : null,
                file.StagedFile.Length,
                file.Sha256)).ToArray(),
            AppliedFiles: appliedFiles.ToArray(),
            FailedFiles: failedFiles.ToArray());
    }

    private static async Task WriteUpdateRecoveryAsync(string recoveryDirectory, UpdateRecoveryInfo updateRecovery)
    {
        const string originalLuaFileName = "prior-lua-original.bytes";
        var originalLuaPath = Path.Combine(recoveryDirectory, originalLuaFileName);
        if (!Path.GetFullPath(originalLuaPath).Equals(Path.GetFullPath(updateRecovery.SnapshotPath), StringComparison.OrdinalIgnoreCase))
            await CopyFileDurablyAsync(updateRecovery.SnapshotPath, originalLuaPath);

        await WriteDurableJsonAsync(Path.Combine(recoveryDirectory, "update-recovery.json"), new UpdateRecoveryJournal(
            SchemaVersion: 1,
            TargetLuaPath: updateRecovery.TargetLuaPath,
            OriginalLuaFile: originalLuaFileName,
            LuaBackupPath: updateRecovery.LuaBackupPath));
    }

    private static async Task WriteDurableJsonAsync<T>(string filePath, T value)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions);
        await stream.FlushAsync();
        stream.Flush(flushToDisk: true);
    }

    private static HubcapImportBaseline CreateBaseline(
        HubcapCatalogGame game,
        IReadOnlyList<ResolvedPackageFile> destinations)
    {
        var lua = destinations.Single(file => string.Equals(Path.GetExtension(file.PackageFile.StagedFile.FileName), ".lua", StringComparison.OrdinalIgnoreCase));
        var inventory = destinations
            .Where(file => string.Equals(Path.GetExtension(file.PackageFile.StagedFile.FileName), ".manifest", StringComparison.OrdinalIgnoreCase))
            .Select(file =>
            {
                var match = ManifestFilePattern.Match(file.PackageFile.StagedFile.FileName);
                return new HubcapImportedDepot(match.Groups["depot"].Value, match.Groups["manifest"].Value, file.PackageFile.StagedFile.FileName);
            })
            .ToArray();
        return new HubcapImportBaseline(
            "Hubcap",
            game.AppId,
            game.Name,
            new HubcapUpstreamMetadata(game.ManifestSize, game.ManifestUpdated, game.UploadedDate),
            game.ObservedAtUtc,
            inventory,
            lua.DestinationPath,
            lua.PackageFile.Sha256,
            DateTimeOffset.UtcNow);
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ComputeSha256Async(stream, cancellationToken);
    }

    private static async Task<string> ComputeSha256Async(Stream stream, CancellationToken cancellationToken)
    {
        if (stream.CanSeek)
            stream.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (stream.CanSeek)
            stream.Position = 0;
        return hash;
    }

    private async Task<HubcapImportBaseline?> LoadCurrentUpdateBaselineAsync(
        HubcapImportBaseline preparedBaseline,
        CancellationToken cancellationToken)
    {
        var baselines = await _baselineStore.LoadAsync(cancellationToken);
        var current = baselines.SingleOrDefault(item => string.Equals(item.AppId, preparedBaseline.AppId, StringComparison.Ordinal));
        if (current is null
            || !string.Equals(current.Source, "Hubcap", StringComparison.Ordinal)
            || !string.Equals(current.Source, preparedBaseline.Source, StringComparison.Ordinal)
            || !string.Equals(current.AppId, preparedBaseline.AppId, StringComparison.Ordinal)
            || !string.Equals(current.GameName, preparedBaseline.GameName, StringComparison.Ordinal)
            || current.UpstreamMetadata != preparedBaseline.UpstreamMetadata
            || current.ObservedAtUtc != preparedBaseline.ObservedAtUtc
            || current.ImportedAtUtc != preparedBaseline.ImportedAtUtc
            || !string.Equals(current.LuaSha256, preparedBaseline.LuaSha256, StringComparison.OrdinalIgnoreCase)
            || !CanonicalPathEquals(current.LuaPath, preparedBaseline.LuaPath)
            || current.ImportedInventory is null
            || preparedBaseline.ImportedInventory is null
            || !current.ImportedInventory.SequenceEqual(preparedBaseline.ImportedInventory))
            return null;

        return current;
    }

    private string ResolveCanonicalLuaPath(string appId)
    {
        var luaFolder = _steamPathService.GetLuaFolder();
        if (string.IsNullOrWhiteSpace(luaFolder) || !Directory.Exists(luaFolder))
            throw new DirectoryNotFoundException("Configured Lua folder is unavailable.");
        return Path.GetFullPath(Path.Combine(luaFolder, appId + ".lua"));
    }

    private static bool CanonicalPathEquals(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static bool HasExactlyOneHardLink(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()
            || !GetFileInformationByHandle(handle, out var information))
            return false;
        return information.NumberOfLinks == 1;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle fileHandle, out FileInformationByHandle information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformationByHandle
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    private async Task<string> CreateDurableLuaBackupAsync(string snapshotPath, string appId, CancellationToken cancellationToken)
    {
        var backupDirectory = Path.Combine(_recoveryRootDirectory, "lua-backups");
        Directory.CreateDirectory(backupDirectory);
        var backupPath = Path.Combine(backupDirectory,
            $"{appId}-{DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}.lua.bak");
        var temporaryPath = backupPath + ".tmp";
        try
        {
            await CopyFileDurablyAsync(snapshotPath, temporaryPath, cancellationToken);
            File.Move(temporaryPath, backupPath);
            return backupPath;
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
                // A leftover temporary backup is not used as a successful backup path.
            }
        }
    }

    private static async Task WriteDurableCopyAsync(Stream source, string destinationPath, CancellationToken cancellationToken)
    {
        if (source.CanSeek)
            source.Position = 0;
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.WriteThrough | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, 81920, cancellationToken);
        await destination.FlushAsync(cancellationToken);
        destination.Flush(flushToDisk: true);
        if (source.CanSeek)
            source.Position = 0;
    }

    private static async Task CopyFileDurablyAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await WriteDurableCopyAsync(source, destinationPath, cancellationToken);
    }

    private static async Task WriteUpdateLuaAndVerifyAsync(
        FileStream targetLua,
        ResolvedPackageFile packageLua,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var source = new FileStream(
            packageLua.PackageFile.StagedFile.FullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        targetLua.Position = 0;
        targetLua.SetLength(0);
        await source.CopyToAsync(targetLua, 81920, cancellationToken);
        await targetLua.FlushAsync(cancellationToken);
        targetLua.Flush(flushToDisk: true);

        var actualHash = await ComputeSha256Async(targetLua, cancellationToken);
        if (targetLua.Length != packageLua.PackageFile.StagedFile.Length
            || !string.Equals(actualHash, packageLua.PackageFile.Sha256, StringComparison.Ordinal))
            throw new IOException("Updated Lua failed byte verification.");
    }

    private static async Task<bool> TryRestoreLuaAsync(FileStream targetLua, string snapshotPath)
    {
        try
        {
            await using var original = new FileStream(
                snapshotPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var expectedHash = await ComputeSha256Async(original, CancellationToken.None);
            original.Position = 0;
            targetLua.Position = 0;
            targetLua.SetLength(0);
            await original.CopyToAsync(targetLua, 81920, CancellationToken.None);
            await targetLua.FlushAsync(CancellationToken.None);
            targetLua.Flush(flushToDisk: true);
            var restoredHash = await ComputeSha256Async(targetLua, CancellationToken.None);
            return string.Equals(restoredHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsStageDirectory(string recoveryDirectory, string stageDirectory) =>
        CanonicalPathEquals(recoveryDirectory, stageDirectory);

    private static bool IsPositiveDecimal(string? value) =>
        !string.IsNullOrEmpty(value)
        && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
        && parsed > 0
        && string.Equals(value, parsed.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private static HubcapPackageImportResult Result(
        HubcapPackageImportStatus status,
        IReadOnlyList<string>? applied = null,
        IReadOnlyList<string>? failed = null,
        IReadOnlyList<string>? conflicts = null,
        string? recoveryDirectory = null,
        HubcapImportBaseline? baseline = null,
        string? luaBackupPath = null) =>
        new(status, applied ?? Array.Empty<string>(), failed ?? Array.Empty<string>(), conflicts ?? Array.Empty<string>(), recoveryDirectory, baseline, luaBackupPath);

    private static string GetDefaultRecoveryDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            throw new InvalidOperationException("Local application data path is unavailable.");

        return Path.Combine(localAppData, "FluentSteamLua", "HubcapImportRecovery");
    }

    private sealed record PackageFile(ArchiveStagedFile StagedFile, string Sha256);

    private sealed record ResolvedPackageFile(PackageFile PackageFile, string DestinationPath);

    private sealed record UpdateRecoveryInfo(string TargetLuaPath, string SnapshotPath, string? LuaBackupPath);

    private sealed record UpdateRecoveryJournal(int SchemaVersion, string TargetLuaPath, string OriginalLuaFile, string? LuaBackupPath);

    private sealed record RecoveryFile(string FileName, string? DestinationPath, long Length, string Sha256);

    private sealed record RecoveryJournal(
        int SchemaVersion,
        string Source,
        DateTimeOffset CreatedAtUtc,
        IReadOnlyList<RecoveryFile> ExpectedFiles,
        IReadOnlyList<string> AppliedFiles,
        IReadOnlyList<string> FailedFiles);

    private sealed class PackageValidationException : Exception
    {
        public PackageValidationException() { }
        public PackageValidationException(Exception innerException) : base("Hubcap package contains invalid Lua text.", innerException) { }
    }
}
