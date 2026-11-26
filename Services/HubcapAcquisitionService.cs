using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SteamLuaManager.Services;

public sealed class HubcapAcquisitionService : IHubcapAcquisitionService, IHubcapUsageReader, IDisposable
{
    private const string ApiOrigin = "https://hubcapmanifest.com";
    private const string ClientName = "hubcap-acquisition";
    private const long MaximumPackageBytes = 1024L * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PackageTransferTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ManualUsageRefreshCooldown = TimeSpan.FromSeconds(10);

    private readonly IHubcapCredentialStore _credentials;
    private readonly IHttpClientProvider _httpClientProvider;
    private readonly IHubcapAcquisitionBlockSource _blockSource;
    private readonly IHubcapPackageImporter _packageImporter;
    private readonly TimeProvider _timeProvider;
    private readonly string _downloadTempRoot;
    private readonly SemaphoreSlim _workflowGate = new(1, 1);
    private readonly object _stateLock = new();
    // Accessed only while holding the workflow gate. It never feeds formal acquisition.
    private (long Generation, DateTimeOffset ExpiresAt, HubcapUsageResult Result)? _manualUsageCache;
    private long _credentialGeneration;
    private bool _authenticationDenied;
    private readonly HubcapRequestCooldown _cooldown;
    private bool _allowanceDenied;
    private bool _disposed;

    public HubcapAcquisitionService(
        IHubcapCredentialStore credentials,
        IHttpClientProvider httpClientProvider,
        IHubcapAcquisitionBlockSource blockSource,
        IHubcapPackageImporter packageImporter,
        TimeProvider? timeProvider = null,
        string? downloadTempRoot = null,
        HubcapRequestCooldown? cooldown = null)
    {
        _credentials = credentials;
        _httpClientProvider = httpClientProvider;
        _blockSource = blockSource;
        _packageImporter = packageImporter;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cooldown = cooldown ?? new HubcapRequestCooldown();
        _downloadTempRoot = downloadTempRoot ?? Path.Combine(Path.GetTempPath(), "FluentSteamLua", "HubcapDownloads");
        _credentials.CredentialChanged += OnCredentialChanged;
    }

    public async Task<HubcapUsageResult> RefreshUsageAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return new HubcapUsageResult(HubcapUsageStatus.Cancelled);
        if (!_workflowGate.Wait(0))
            return new HubcapUsageResult(HubcapUsageStatus.AlreadyInProgress);

        try
        {
            var generation = Volatile.Read(ref _credentialGeneration);
            var blocked = GetCurrentBlock(generation);
            if (blocked is not null)
                return new HubcapUsageResult(ToUsageStatus(blocked.Status), RetryAtUtc: blocked.RetryAt);

            string? key;
            try
            {
                key = _credentials.LoadKey();
            }
            catch
            {
                return new HubcapUsageResult(_credentials.HasSavedKey
                    ? HubcapUsageStatus.CredentialUnavailable
                    : HubcapUsageStatus.MissingCredential);
            }

            if (string.IsNullOrWhiteSpace(key))
                return new HubcapUsageResult(_credentials.HasSavedKey
                    ? HubcapUsageStatus.CredentialUnavailable
                    : HubcapUsageStatus.MissingCredential);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return new HubcapUsageResult(HubcapUsageStatus.CredentialChanged);
            if (cancellationToken.IsCancellationRequested)
                return new HubcapUsageResult(HubcapUsageStatus.Cancelled);
            if (_manualUsageCache is { } cached && cached.Generation == generation &&
                _timeProvider.GetUtcNow() < cached.ExpiresAt)
                return cached.Result;

            HttpClient client;
            try
            {
                client = _httpClientProvider.GetClientWithoutRedirects(ClientName, RequestTimeout);
            }
            catch
            {
                return new HubcapUsageResult(HubcapUsageStatus.Unavailable);
            }

            if (cancellationToken.IsCancellationRequested)
                return new HubcapUsageResult(HubcapUsageStatus.Cancelled);

            var allowanceResult = await FetchAllowanceAsync(client, key, generation, cancellationToken);
            if (allowanceResult.Status is { } status)
                return new HubcapUsageResult(ToUsageStatus(status), RetryAtUtc: allowanceResult.RetryAt);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return new HubcapUsageResult(HubcapUsageStatus.CredentialChanged);

            var result = new HubcapUsageResult(
                allowanceResult.UsageStatus ?? HubcapUsageStatus.Unknown,
                allowanceResult.UsageSnapshot,
                allowanceResult.RetryAt);
            _manualUsageCache = (generation, _timeProvider.GetUtcNow() + ManualUsageRefreshCooldown, result);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new HubcapUsageResult(HubcapUsageStatus.Cancelled);
        }
        catch
        {
            return new HubcapUsageResult(HubcapUsageStatus.Unavailable);
        }
        finally
        {
            _workflowGate.Release();
        }
    }

    public Task<HubcapAcquisitionResult> AcquireUpdateOnceAsync(
        HubcapCatalogGame game,
        Func<HubcapAcquisitionPrompt, CancellationToken, Task<bool>> confirmAsync,
        Func<string, CancellationToken, Task<bool>> confirmBackupAndReplaceAsync,
        CancellationToken cancellationToken = default) =>
        AcquireWorkflowAsync(
            game,
            confirmAsync,
            confirmBackupAndReplaceAsync,
            isUpdate: true,
            cancellationToken: cancellationToken);

    public Task<HubcapAcquisitionResult> AcquireOnceAsync(
        HubcapCatalogGame game,
        Func<HubcapAcquisitionPrompt, CancellationToken, Task<bool>> confirmAsync,
        CancellationToken cancellationToken = default) =>
        AcquireWorkflowAsync(
            game,
            confirmAsync,
            confirmBackupAndReplaceAsync: null,
            isUpdate: false,
            cancellationToken: cancellationToken);

    private async Task<HubcapAcquisitionResult> AcquireWorkflowAsync(
        HubcapCatalogGame game,
        Func<HubcapAcquisitionPrompt, CancellationToken, Task<bool>> confirmAsync,
        Func<string, CancellationToken, Task<bool>>? confirmBackupAndReplaceAsync,
        bool isUpdate,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Result(HubcapAcquisitionStatus.Cancelled);
        if (game is null || !IsDecimalId(game.AppId) || string.IsNullOrWhiteSpace(game.Name) ||
            game.ManifestAvailable == false || confirmAsync is null ||
            (isUpdate && confirmBackupAndReplaceAsync is null))
            return Result(HubcapAcquisitionStatus.InvalidSelection);
        if (!_workflowGate.Wait(0))
            return Result(HubcapAcquisitionStatus.AlreadyInProgress);

        var attempted = false;
        try
        {
            var generation = Volatile.Read(ref _credentialGeneration);
            var blocked = GetCurrentBlock(generation);
            if (blocked is not null)
                return blocked;

            string? key;
            try
            {
                key = _credentials.LoadKey();
            }
            catch
            {
                return Result(_credentials.HasSavedKey
                    ? HubcapAcquisitionStatus.CredentialUnavailable
                    : HubcapAcquisitionStatus.MissingCredential);
            }

            if (string.IsNullOrWhiteSpace(key))
                return Result(_credentials.HasSavedKey
                    ? HubcapAcquisitionStatus.CredentialUnavailable
                    : HubcapAcquisitionStatus.MissingCredential);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapAcquisitionStatus.CredentialChanged);

            HttpClient client;
            try
            {
                client = _httpClientProvider.GetClientWithoutRedirects(ClientName, RequestTimeout);
            }
            catch
            {
                return Result(HubcapAcquisitionStatus.Unavailable);
            }

            _manualUsageCache = null;
            var allowanceResult = await FetchAllowanceAsync(client, key, generation, cancellationToken);
            if (allowanceResult.Status is { } status)
                return Result(status, retryAt: allowanceResult.RetryAt);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapAcquisitionStatus.CredentialChanged);

            blocked = GetCurrentBlock(generation);
            if (blocked is not null)
                return blocked;

            var allowance = allowanceResult.Snapshot!;
            if (allowance.State == HubcapAllowanceState.Denied)
            {
                lock (_stateLock)
                {
                    if (_credentialGeneration == generation)
                        _allowanceDenied = true;
                }
                return Result(HubcapAcquisitionStatus.AllowanceDenied);
            }

            if (allowance.State == HubcapAllowanceState.Unknown)
            {
                lock (_stateLock)
                {
                    if (_credentialGeneration != generation)
                        return Result(HubcapAcquisitionStatus.CredentialChanged);
                    if (_allowanceDenied)
                        return Result(HubcapAcquisitionStatus.AllowanceDenied);
                }
            }
            else if (allowance.State == HubcapAllowanceState.Known)
            {
                lock (_stateLock)
                {
                    if (_credentialGeneration != generation)
                        return Result(HubcapAcquisitionStatus.CredentialChanged);
                    if (allowance.Remaining is > 0)
                        _allowanceDenied = false;
                }
            }

            if (cancellationToken.IsCancellationRequested)
                return Result(HubcapAcquisitionStatus.Cancelled);

            bool initiallyConfirmed;
            try
            {
                initiallyConfirmed = await confirmAsync(
                    new HubcapAcquisitionPrompt(HubcapConfirmationStage.Initial, allowance), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Result(HubcapAcquisitionStatus.Cancelled);
            }
            catch
            {
                return Result(HubcapAcquisitionStatus.Unavailable);
            }

            if (!initiallyConfirmed)
                return Result(HubcapAcquisitionStatus.Cancelled);
            if (cancellationToken.IsCancellationRequested)
                return Result(HubcapAcquisitionStatus.Cancelled);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapAcquisitionStatus.CredentialChanged);
            blocked = GetCurrentBlock(generation);
            if (blocked is not null)
                return blocked;

            if (allowance.State == HubcapAllowanceState.Unknown)
            {
                bool unknownAllowanceConfirmed;
                try
                {
                    unknownAllowanceConfirmed = await confirmAsync(
                        new HubcapAcquisitionPrompt(HubcapConfirmationStage.UnknownAllowanceSecond, allowance),
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return Result(HubcapAcquisitionStatus.Cancelled);
                }
                catch
                {
                    return Result(HubcapAcquisitionStatus.Unavailable);
                }

                if (!unknownAllowanceConfirmed || cancellationToken.IsCancellationRequested)
                    return Result(HubcapAcquisitionStatus.Cancelled);
                if (generation != Volatile.Read(ref _credentialGeneration))
                    return Result(HubcapAcquisitionStatus.CredentialChanged);
                blocked = GetCurrentBlock(generation);
                if (blocked is not null)
                    return blocked;
            }

            if (cancellationToken.IsCancellationRequested)
                return Result(HubcapAcquisitionStatus.Cancelled);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapAcquisitionStatus.CredentialChanged);
            blocked = GetCurrentBlock(generation);
            if (blocked is not null)
                return blocked;

            HubcapPreparedUpdate? preparedUpdate = null;
            if (isUpdate)
            {
                (HubcapPreparedUpdate? Update, HubcapPackageImportResult? Failure) preparation;
                try
                {
                    preparation = await _packageImporter.PrepareUpdateAsync(
                        game.AppId,
                        confirmBackupAndReplaceAsync!,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return Result(HubcapAcquisitionStatus.Cancelled);
                }
                catch
                {
                    return Result(HubcapAcquisitionStatus.ImportFailed);
                }

                if (cancellationToken.IsCancellationRequested)
                    return Result(HubcapAcquisitionStatus.Cancelled, importResult: preparation.Failure);
                if (generation != Volatile.Read(ref _credentialGeneration))
                    return Result(HubcapAcquisitionStatus.CredentialChanged, importResult: preparation.Failure);
                blocked = GetCurrentBlock(generation);
                if (blocked is not null)
                    return Result(blocked.Status, importResult: preparation.Failure, retryAt: blocked.RetryAt);
                if (preparation.Failure is { } failure)
                    return Result(
                        failure.Status == HubcapPackageImportStatus.Cancelled
                            ? HubcapAcquisitionStatus.Cancelled
                            : HubcapAcquisitionStatus.ImportFailed,
                        importResult: failure);
                preparedUpdate = preparation.Update;
                if (preparedUpdate is null)
                    return Result(HubcapAcquisitionStatus.ImportFailed);
            }

            var formalResult = await DownloadAndImportAsync(
                client,
                game,
                key,
                generation,
                cancellationToken,
                () => attempted = true,
                preparedUpdate);
            attempted = formalResult.Attempted;
            return Result(formalResult.Status, attempted, formalResult.ImportResult, formalResult.RetryAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result(HubcapAcquisitionStatus.Cancelled, attempted);
        }
        catch
        {
            return Result(HubcapAcquisitionStatus.Unavailable, attempted);
        }
        finally
        {
            _workflowGate.Release();
        }
    }

    private async Task<AllowanceFetchResult> FetchAllowanceAsync(
        HttpClient client,
        string key,
        long generation,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            if (generation != Volatile.Read(ref _credentialGeneration))
                return new(null, null, HubcapAcquisitionStatus.CredentialChanged, null, null);

            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiOrigin}/api/v1/user/stats");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAt = _cooldown.ObserveRateLimit(response, _timeProvider.GetUtcNow());
                return generation == Volatile.Read(ref _credentialGeneration)
                    ? new(null, null, HubcapAcquisitionStatus.RateLimited, retryAt, null)
                    : new(null, null, HubcapAcquisitionStatus.CredentialChanged, null, null);
            }
            if (generation != Volatile.Read(ref _credentialGeneration))
                return new(null, null, HubcapAcquisitionStatus.CredentialChanged, null, null);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                RecordAuthenticationDenial(generation);
                return new(null, null, HubcapAcquisitionStatus.AuthenticationFailed, null, null);
            }
            if (!response.IsSuccessStatusCode || (int)response.StatusCode is >= 300 and < 400)
                return new(UnknownAllowance(), null, null, null, HubcapUsageStatus.Unavailable);

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return new(null, null, HubcapAcquisitionStatus.CredentialChanged, null, null);

            var allowance = ParseAllowance(json, out var usageSnapshot);
            var usageStatus = usageSnapshot is null ? HubcapUsageStatus.Unknown : HubcapUsageStatus.Success;
            return new(allowance, usageSnapshot, null, null, usageStatus);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(null, null, HubcapAcquisitionStatus.Cancelled, null, null);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new(UnknownAllowance(), null, null, null, HubcapUsageStatus.Unavailable);
        }
        catch
        {
            return new(UnknownAllowance(), null, null, null, HubcapUsageStatus.Unavailable);
        }
    }

    private async Task<(HubcapAcquisitionStatus Status, bool Attempted, HubcapPackageImportResult? ImportResult, DateTimeOffset? RetryAt)> DownloadAndImportAsync(
        HttpClient client,
        HubcapCatalogGame game,
        string key,
        long generation,
        CancellationToken cancellationToken,
        Action markAttempted,
        HubcapPreparedUpdate? preparedUpdate)
    {
        var attempted = false;
        string? temporaryDirectory = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiOrigin}/api/v1/manifest/{game.AppId}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/zip"));

            // HttpClient.Timeout only covers headers with ResponseHeadersRead.
            using var transferDeadline = new CancellationTokenSource(PackageTransferTimeout, _timeProvider);
            using var transferCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, transferDeadline.Token);
            var transferToken = transferCancellation.Token;
            Task<HttpResponseMessage> sendTask;
            lock (_stateLock)
            {
                if (generation != _credentialGeneration)
                    return (HubcapAcquisitionStatus.CredentialChanged, false, null, null);
                if (cancellationToken.IsCancellationRequested)
                    return (HubcapAcquisitionStatus.Cancelled, false, null, null);
                if (_authenticationDenied)
                    return (HubcapAcquisitionStatus.AuthenticationFailed, false, null, null);
                if (_cooldown.GetRetryAt(_timeProvider.GetUtcNow()) is { } retryAt)
                    return (HubcapAcquisitionStatus.RateLimited, false, null, retryAt);
                attempted = true;
                markAttempted();
                sendTask = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, transferToken);
            }

            using var response = await sendTask;
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAt = _cooldown.ObserveRateLimit(response, _timeProvider.GetUtcNow());
                return generation == Volatile.Read(ref _credentialGeneration)
                    ? (HubcapAcquisitionStatus.RateLimited, attempted, null, retryAt)
                    : (HubcapAcquisitionStatus.CredentialChanged, attempted, null, null);
            }
            if (generation != Volatile.Read(ref _credentialGeneration))
                return (HubcapAcquisitionStatus.CredentialChanged, attempted, null, null);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                RecordAuthenticationDenial(generation);
                return (HubcapAcquisitionStatus.AuthenticationFailed, attempted, null, null);
            }
            if ((int)response.StatusCode is >= 300 and < 400)
                return (HubcapAcquisitionStatus.RedirectRejected, attempted, null, null);
            if (!response.IsSuccessStatusCode)
                return (HubcapAcquisitionStatus.Unavailable, attempted, null, null);
            if (response.Content.Headers.ContentLength is > MaximumPackageBytes)
                return (HubcapAcquisitionStatus.Unavailable, attempted, null, null);

            temporaryDirectory = Path.Combine(_downloadTempRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporaryDirectory);
            var archivePath = Path.Combine(temporaryDirectory, "package.zip");
            await using (var source = await response.Content.ReadAsStreamAsync(transferToken))
            await using (var destination = new FileStream(
                archivePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(), transferToken);
                    if (read == 0)
                        break;
                    if (total > MaximumPackageBytes - read)
                        return (HubcapAcquisitionStatus.Unavailable, attempted, null, null);
                    total += read;
                    await destination.WriteAsync(buffer.AsMemory(0, read), transferToken);
                }
            }

            transferToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref _credentialGeneration))
                return (HubcapAcquisitionStatus.CredentialChanged, attempted, null, null);
            if (cancellationToken.IsCancellationRequested)
                return (HubcapAcquisitionStatus.Cancelled, attempted, null, null);

            HubcapPackageImportResult importResult;
            try
            {
                importResult = preparedUpdate is null
                    ? await _packageImporter.ImportAsync(archivePath, game, cancellationToken)
                    : await _packageImporter.ImportUpdateAsync(archivePath, game, preparedUpdate, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (HubcapAcquisitionStatus.Cancelled, attempted, null, null);
            }
            catch
            {
                return (HubcapAcquisitionStatus.ImportFailed, attempted, null, null);
            }

            if (importResult.Status == HubcapPackageImportStatus.Success)
                return (HubcapAcquisitionStatus.Success, attempted, importResult, null);
            if (generation != Volatile.Read(ref _credentialGeneration))
                return (HubcapAcquisitionStatus.CredentialChanged, attempted, importResult, null);
            if (importResult.Status == HubcapPackageImportStatus.Cancelled || cancellationToken.IsCancellationRequested)
                return (HubcapAcquisitionStatus.Cancelled, attempted, importResult, null);
            return (HubcapAcquisitionStatus.ImportFailed, attempted, importResult, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (HubcapAcquisitionStatus.Cancelled, attempted, null, null);
        }
        catch
        {
            return (HubcapAcquisitionStatus.Unavailable, attempted, null, null);
        }
        finally
        {
            if (temporaryDirectory is not null)
                TryDeleteDirectory(temporaryDirectory);
        }
    }

    private HubcapAcquisitionResult? GetCurrentBlock(long generation)
    {
        if (generation != Volatile.Read(ref _credentialGeneration))
            return Result(HubcapAcquisitionStatus.CredentialChanged);

        lock (_stateLock)
        {
            if (_authenticationDenied)
                return Result(HubcapAcquisitionStatus.AuthenticationFailed);
            if (_cooldown.GetRetryAt(_timeProvider.GetUtcNow()) is { } retryAt)
                return Result(HubcapAcquisitionStatus.RateLimited, retryAt: retryAt);
        }

        HubcapAcquisitionBlock? block;
        try
        {
            block = _blockSource.GetAcquisitionBlock();
        }
        catch
        {
            return Result(HubcapAcquisitionStatus.Unavailable);
        }

        return block?.Status switch
        {
            HubcapAcquisitionStatus.AuthenticationFailed => Result(HubcapAcquisitionStatus.AuthenticationFailed),
            HubcapAcquisitionStatus.RateLimited => Result(HubcapAcquisitionStatus.RateLimited, retryAt: block.RetryAt),
            null => null,
            _ => Result(HubcapAcquisitionStatus.Unavailable)
        };
    }

    private HubcapAllowanceSnapshot ParseAllowance(string json, out HubcapUsageSnapshot? usageSnapshot)
    {
        usageSnapshot = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return UnknownAllowance();

            var hasLimit = TryGetNonNegativeInteger(root, "daily_limit", out var limit);
            var hasUsage = TryGetNonNegativeInteger(root, "daily_usage", out var usage);
            long? remaining = hasLimit && hasUsage
                ? Math.Max(0, limit - usage)
                : null;
            bool? canMakeRequests = root.TryGetProperty("can_make_requests", out var permission)
                ? permission.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                }
                : null;

            if (hasLimit && hasUsage)
            {
                usageSnapshot = new HubcapUsageSnapshot(
                    usage,
                    limit,
                    remaining!.Value,
                    _timeProvider.GetUtcNow(),
                    canMakeRequests);
            }

            if (canMakeRequests is false)
                return DeniedAllowance(HubcapAllowanceDenialReason.RequestsNotPermitted, remaining);
            if (remaining == 0)
                return DeniedAllowance(HubcapAllowanceDenialReason.Exhausted, 0);
            if (!hasLimit || !hasUsage || canMakeRequests is not true)
                return UnknownAllowance();

            return new HubcapAllowanceSnapshot(HubcapAllowanceState.Known, remaining, _timeProvider.GetUtcNow());
        }
        catch (JsonException)
        {
            return UnknownAllowance();
        }
    }

    private HubcapAllowanceSnapshot UnknownAllowance() =>
        new(HubcapAllowanceState.Unknown, null, _timeProvider.GetUtcNow());

    private HubcapAllowanceSnapshot DeniedAllowance(HubcapAllowanceDenialReason reason, long? remaining) =>
        new(HubcapAllowanceState.Denied, remaining, _timeProvider.GetUtcNow(), DenialReason: reason);

    private static bool TryGetNonNegativeInteger(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number &&
               TryParseNonNegativeIntegral(element.GetRawText(), out value);
    }

    private static bool TryParseNonNegativeIntegral(string raw, out long value)
    {
        value = 0;
        if (raw.Length == 0)
            return false;

        var lowercaseExponent = raw.IndexOf('e');
        var uppercaseExponent = raw.IndexOf('E');
        var exponentIndex = lowercaseExponent >= 0 ? lowercaseExponent : uppercaseExponent;
        var mantissaEnd = exponentIndex >= 0 ? exponentIndex : raw.Length;
        var signLength = raw[0] == '-' ? 1 : 0;
        if (signLength == mantissaEnd)
            return false;

        var decimalPoint = raw.IndexOf('.', signLength, mantissaEnd - signLength);
        var fractionDigits = decimalPoint < 0 ? 0 : mantissaEnd - decimalPoint - 1;
        var digits = raw[signLength..mantissaEnd].Replace(".", string.Empty);
        if (digits.Length == 0)
            return false;

        var significantDigits = digits.TrimStart('0');
        if (significantDigits.Length == 0)
            return true;
        if (signLength != 0)
            return false;

        long exponent = 0;
        if (exponentIndex >= 0 && !long.TryParse(
                raw[(exponentIndex + 1)..],
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out exponent))
            return false;

        long scale;
        try
        {
            scale = checked((long)fractionDigits - exponent);
        }
        catch (OverflowException)
        {
            return false;
        }

        if (scale > 0)
        {
            if (scale > significantDigits.Length)
                return false;

            var retainedLength = significantDigits.Length - (int)scale;
            for (var index = retainedLength; index < significantDigits.Length; index++)
            {
                if (significantDigits[index] != '0')
                    return false;
            }
            significantDigits = significantDigits[..retainedLength];
        }
        else if (scale < 0)
        {
            if (scale == long.MinValue)
                return false;
            var appendedZeros = -scale;
            if (appendedZeros > 19 - significantDigits.Length)
                return false;
            significantDigits += new string('0', (int)appendedZeros);
        }

        return significantDigits.Length <= 19 &&
               long.TryParse(significantDigits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private void RecordAuthenticationDenial(long generation)
    {
        lock (_stateLock)
        {
            if (_credentialGeneration == generation)
                _authenticationDenied = true;
        }
    }

    private void OnCredentialChanged()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _credentialGeneration);
            _authenticationDenied = false;
            _allowanceDenied = false;
        }
    }

    private static HubcapUsageStatus ToUsageStatus(HubcapAcquisitionStatus status) => status switch
    {
        HubcapAcquisitionStatus.AlreadyInProgress => HubcapUsageStatus.AlreadyInProgress,
        HubcapAcquisitionStatus.MissingCredential => HubcapUsageStatus.MissingCredential,
        HubcapAcquisitionStatus.CredentialUnavailable => HubcapUsageStatus.CredentialUnavailable,
        HubcapAcquisitionStatus.AuthenticationFailed => HubcapUsageStatus.AuthenticationFailed,
        HubcapAcquisitionStatus.RateLimited => HubcapUsageStatus.RateLimited,
        HubcapAcquisitionStatus.Cancelled => HubcapUsageStatus.Cancelled,
        HubcapAcquisitionStatus.CredentialChanged => HubcapUsageStatus.CredentialChanged,
        _ => HubcapUsageStatus.Unavailable
    };

    private static bool IsDecimalId(string? value) =>
        !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit);

    private static HubcapAcquisitionResult Result(
        HubcapAcquisitionStatus status,
        bool attempted = false,
        HubcapPackageImportResult? importResult = null,
        DateTimeOffset? retryAt = null) =>
        new(status, attempted, importResult, retryAt);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Do not turn a completed acquisition outcome into a false success/error due to temp cleanup.
        }
    }

    private sealed record AllowanceFetchResult(
        HubcapAllowanceSnapshot? Snapshot,
        HubcapUsageSnapshot? UsageSnapshot,
        HubcapAcquisitionStatus? Status,
        DateTimeOffset? RetryAt,
        HubcapUsageStatus? UsageStatus);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _credentials.CredentialChanged -= OnCredentialChanged;
        _workflowGate.Dispose();
    }
}
