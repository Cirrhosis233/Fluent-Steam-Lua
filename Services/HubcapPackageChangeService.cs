using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SteamLuaManager.Services;

public sealed class HubcapPackageChangeService : IHubcapPackageChangeService, IDisposable
{
    private static readonly TimeSpan Freshness = TimeSpan.FromHours(6);
    private static readonly TimeSpan ManualCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private readonly IHubcapCredentialStore _credentials;
    private readonly IHubcapBaselineStore _baselines;
    private readonly IHubcapCatalogService _catalog;
    private readonly IHttpClientProvider _http;
    private readonly IHubcapAcquisitionBlockSource _blocks;
    private readonly TimeProvider _clock;
    private readonly HubcapCheckStateStore _store;
    private readonly HubcapRequestCooldown _cooldown;
    private CancellationTokenSource? _activeRun;
    private long _generation;
    private int _busy;
    private int _disposed;

    public HubcapPackageChangeService(
        IHubcapCredentialStore credentials,
        IHubcapBaselineStore baselineStore,
        IHubcapCatalogService catalog,
        IHttpClientProvider httpClientProvider,
        IHubcapAcquisitionBlockSource acquisitionBlockSource,
        TimeProvider? timeProvider = null,
        string? statePath = null,
        HubcapRequestCooldown? cooldown = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(baselineStore);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(httpClientProvider);
        ArgumentNullException.ThrowIfNull(acquisitionBlockSource);
        _credentials = credentials;
        _baselines = baselineStore;
        _catalog = catalog;
        _http = httpClientProvider;
        _blocks = acquisitionBlockSource;
        _clock = timeProvider ?? TimeProvider.System;
        _store = new HubcapCheckStateStore(statePath);
        _cooldown = cooldown ?? new HubcapRequestCooldown();
        _credentials.CredentialChanged += OnCredentialChanged;
    }

    public async Task<HubcapPackageCheckReport> CheckOnStartupAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            return Report(HubcapPackageCheckStatus.Cancelled);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return Report(HubcapPackageCheckStatus.AlreadyInProgress);
        var generation = Volatile.Read(ref _generation);
        CancellationTokenSource? active = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60), _clock);
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            active = run;
            Volatile.Write(ref _activeRun, run);
            EnsureCurrent(generation, run.Token);
            string? key;
            try
            {
                key = _credentials.LoadKey();
                if (string.IsNullOrWhiteSpace(key))
                    return Report(_credentials.HasSavedKey ? HubcapPackageCheckStatus.CredentialUnavailable : HubcapPackageCheckStatus.MissingCredential);
            }
            catch (Exception) { return Report(HubcapPackageCheckStatus.CredentialUnavailable); }
            EnsureCurrent(generation, run.Token);
            return await CheckTrackedPackagesOnStartupAsync(key, generation, run.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return Report(CancellationStatus(generation, cancellationToken)); }
        catch (InvalidDataException) { return Report(HubcapPackageCheckStatus.StateUnavailable); }
        catch (IOException) { return Report(HubcapPackageCheckStatus.StateUnavailable); }
        catch (UnauthorizedAccessException) { return Report(HubcapPackageCheckStatus.StateUnavailable); }
        catch (Exception) { return Report(HubcapPackageCheckStatus.Unavailable); }
        finally
        {
            Interlocked.CompareExchange(ref _activeRun, null, active);
            Volatile.Write(ref _busy, 0);
        }
    }

    public async Task<HubcapManualCheckReport> CheckAllTrackedAsync(
        IProgress<HubcapManualCheckProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            return ManualReport(HubcapPackageCheckStatus.Cancelled, null);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return ManualReport(HubcapPackageCheckStatus.AlreadyInProgress, null);

        var generation = Volatile.Read(ref _generation);
        CancellationTokenSource? active = null;
        var observations = new List<HubcapPackageChangeResult>();
        int? totalTracked = null;
        try
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            active = run;
            Volatile.Write(ref _activeRun, run);
            EnsureCurrent(generation, run.Token);

            string? key;
            try
            {
                key = _credentials.LoadKey();
                EnsureCurrent(generation, run.Token);
                if (string.IsNullOrWhiteSpace(key))
                    return ManualReport(_credentials.HasSavedKey ? HubcapPackageCheckStatus.CredentialUnavailable : HubcapPackageCheckStatus.MissingCredential, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return ManualFailureReport(generation, HubcapPackageCheckStatus.CredentialUnavailable, null, observations);
            }

            var baselines = await _baselines.LoadAsync(run.Token).ConfigureAwait(false);
            EnsureCurrent(generation, run.Token);
            totalTracked = baselines.Count;
            if (baselines.Count == 0)
                return ManualReport(HubcapPackageCheckStatus.Completed, 0);

            EnsureCurrent(generation, run.Token);
            FileStream lease;
            try
            {
                lease = _store.AcquireLease();
            }
            catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
            {
                return ManualReport(HubcapPackageCheckStatus.AlreadyInProgress, totalTracked);
            }

            using var heldLease = lease;
            var state = await _store.LoadAsync(run.Token).ConfigureAwait(false);
            EnsureCurrent(generation, run.Token);
            var identity = Digest(key);
            var baselineIdentities = baselines.ToDictionary(baseline => baseline.AppId, BaselineIdentity, StringComparer.Ordinal);
            state.Results!.RemoveAll(entry => entry.CredentialIdentity != identity ||
                !baselineIdentities.TryGetValue(entry.AppId, out var baselineIdentity) || baselineIdentity != entry.BaselineIdentity);
            if (state.AuthenticationDeniedCredentialIdentity != identity)
                state.AuthenticationDeniedCredentialIdentity = null;

            var sharedBlock = ObserveSharedBlock(state, identity);
            if (sharedBlock.HasValue)
            {
                await _store.SaveAsync(state).ConfigureAwait(false);
                EnsureCurrent(generation, run.Token);
                return ManualReport(sharedBlock.Value, totalTracked,
                    retryAtUtc: sharedBlock == HubcapPackageCheckStatus.RateLimited ? state.RateLimitUntilUtc : null);
            }
            if (state.AuthenticationDeniedCredentialIdentity == identity)
                return ManualReport(HubcapPackageCheckStatus.AuthenticationFailed, totalTracked);

            var now = _clock.GetUtcNow();
            if (state.RateLimitUntilUtc is { } rateUntil && now < rateUntil)
                return ManualReport(HubcapPackageCheckStatus.RateLimited, totalTracked, retryAtUtc: rateUntil);
            if (state.LastManualRunStartedAtUtc is { } lastManualStart && now < lastManualStart + ManualCooldown)
                return ManualReport(HubcapPackageCheckStatus.Deferred, totalTracked, retryAtUtc: lastManualStart + ManualCooldown);

            var selected = baselines
                .OrderBy(baseline => state.Results.FirstOrDefault(entry => entry.AppId == baseline.AppId)?.CheckedAtUtc ?? DateTimeOffset.MinValue)
                .ThenBy(baseline => baseline.AppId, StringComparer.Ordinal)
                .ToArray();
            for (var offset = 0; offset < selected.Length; offset += 20)
            {
                EnsureCurrent(generation, run.Token);
                var batch = selected.Skip(offset).Take(20).ToArray();
                var batchStartedAt = _clock.GetUtcNow();
                state.LastManualRunStartedAtUtc = batchStartedAt;
                await _store.SaveAsync(state).ConfigureAwait(false);
                EnsureCurrent(generation, run.Token);

                var batchState = new HubcapCheckStateDocument
                {
                    SchemaVersion = state.SchemaVersion,
                    LastNetworkRunStartedAtUtc = state.LastNetworkRunStartedAtUtc,
                    LastManualRunStartedAtUtc = batchStartedAt,
                    RateLimitUntilUtc = state.RateLimitUntilUtc,
                    AuthenticationDeniedCredentialIdentity = state.AuthenticationDeniedCredentialIdentity,
                    Results = new List<HubcapCheckStateEntry>(batch.Length)
                };
                foreach (var baseline in batch)
                {
                    batchState.Results!.Add(new HubcapCheckStateEntry
                    {
                        AppId = baseline.AppId,
                        GameName = baseline.GameName,
                        BaselineIdentity = baselineIdentities[baseline.AppId],
                        CredentialIdentity = identity,
                        Kind = HubcapPackageChangeKind.Unknown,
                        CheckedAtUtc = batchStartedAt
                    });
                }

                var batchObservedIds = new HashSet<string>(StringComparer.Ordinal);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60), _clock);
                using var batchRun = CancellationTokenSource.CreateLinkedTokenSource(run.Token, deadline.Token);
                HubcapPackageCheckStatus status;
                try
                {
                    status = await CheckNetworkAsync(
                        batch,
                        batchState,
                        key,
                        identity,
                        generation,
                        batchRun.Token,
                        cancellationToken,
                        bypassLibraryCache: true,
                        onObserved: baseline =>
                        {
                            EnsureCurrent(generation, batchRun.Token);
                            if (!batchObservedIds.Add(baseline.AppId))
                                return;
                            var entry = batchState.Results!.Single(result => result.AppId == baseline.AppId);
                            observations.Add(ToChangeResult(entry));
                            progress?.Report(new HubcapManualCheckProgress(observations.Count, totalTracked.Value));
                        }).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    status = CancellationStatus(generation, cancellationToken);
                }
                catch (Exception)
                {
                    // Never persist raw provider bodies, exception diagnostics or credentials.
                    status = HubcapPackageCheckStatus.Unavailable;
                }

                state.RateLimitUntilUtc = batchState.RateLimitUntilUtc;
                state.AuthenticationDeniedCredentialIdentity = batchState.AuthenticationDeniedCredentialIdentity;
                if (generation != Volatile.Read(ref _generation) || status == HubcapPackageCheckStatus.CredentialChanged)
                {
                    state.Results!.Clear();
                    state.AuthenticationDeniedCredentialIdentity = null;
                    observations.Clear();
                    await _store.SaveAsync(state).ConfigureAwait(false);
                    return ManualReport(HubcapPackageCheckStatus.CredentialChanged, totalTracked);
                }

                foreach (var appId in batchObservedIds)
                {
                    var entry = batchState.Results!.Single(result => result.AppId == appId);
                    state.Results!.RemoveAll(result => result.AppId == appId);
                    state.Results!.Add(CopyEntry(entry));
                }
                if (cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                    status = HubcapPackageCheckStatus.Cancelled;
                await _store.SaveAsync(state).ConfigureAwait(false);
                if (generation != Volatile.Read(ref _generation))
                {
                    state.Results!.Clear();
                    state.AuthenticationDeniedCredentialIdentity = null;
                    await _store.SaveAsync(state).ConfigureAwait(false);
                    return ManualReport(HubcapPackageCheckStatus.CredentialChanged, totalTracked);
                }
                EnsureCurrent(generation, run.Token);

                if (status != HubcapPackageCheckStatus.Completed)
                    return ManualReport(status, totalTracked, observations,
                        retryAtUtc: status == HubcapPackageCheckStatus.RateLimited ? state.RateLimitUntilUtc : null);
            }

            EnsureCurrent(generation, run.Token);
            return ManualReport(HubcapPackageCheckStatus.Completed, totalTracked, observations);
        }
        catch (OperationCanceledException)
        {
            return ManualFailureReport(generation, CancellationStatus(generation, cancellationToken), totalTracked, observations);
        }
        catch (InvalidDataException)
        {
            return ManualFailureReport(generation, HubcapPackageCheckStatus.StateUnavailable, totalTracked, observations);
        }
        catch (IOException)
        {
            return ManualFailureReport(generation, HubcapPackageCheckStatus.StateUnavailable, totalTracked, observations);
        }
        catch (UnauthorizedAccessException)
        {
            return ManualFailureReport(generation, HubcapPackageCheckStatus.StateUnavailable, totalTracked, observations);
        }
        catch (Exception)
        {
            return ManualFailureReport(generation, HubcapPackageCheckStatus.Unavailable, totalTracked, observations);
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeRun, null, active);
            Volatile.Write(ref _busy, 0);
        }
    }

    private async Task<HubcapPackageCheckReport> CheckTrackedPackagesOnStartupAsync(string key, long generation, CancellationToken runToken, CancellationToken callerToken)
    {
        var baselines = await _baselines.LoadAsync(runToken).ConfigureAwait(false);
        if (baselines.Count == 0) return Report(HubcapPackageCheckStatus.Completed);
        EnsureCurrent(generation, runToken);
        FileStream lease;
        try { lease = _store.AcquireLease(); }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
        {
            return Report(HubcapPackageCheckStatus.AlreadyInProgress);
        }
        using var heldLease = lease;
        var state = await _store.LoadAsync(runToken).ConfigureAwait(false);
        var identity = Digest(key);
        var baselineIdentities = baselines.ToDictionary(baseline => baseline.AppId, BaselineIdentity, StringComparer.Ordinal);
        state.Results!.RemoveAll(entry => entry.CredentialIdentity != identity ||
            !baselineIdentities.TryGetValue(entry.AppId, out var baselineIdentity) || baselineIdentity != entry.BaselineIdentity);
        if (state.AuthenticationDeniedCredentialIdentity != identity) state.AuthenticationDeniedCredentialIdentity = null;
        var sharedBlock = ObserveSharedBlock(state, identity);
        if (sharedBlock.HasValue) await _store.SaveAsync(state).ConfigureAwait(false);
        EnsureCurrent(generation, runToken);
        if (state.AuthenticationDeniedCredentialIdentity == identity)
            return FromState(HubcapPackageCheckStatus.AuthenticationFailed, state);
        var now = _clock.GetUtcNow();
        if (state.RateLimitUntilUtc is { } rateUntil && now < rateUntil)
            return FromState(HubcapPackageCheckStatus.RateLimited, state);
        if (state.LastNetworkRunStartedAtUtc is { } started && now < started + Freshness)
            return FromState(HubcapPackageCheckStatus.Cached, state);

        var selected = baselines.OrderBy(baseline => state.Results.FirstOrDefault(entry => entry.AppId == baseline.AppId)?.CheckedAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(baseline => baseline.AppId, StringComparer.Ordinal).Take(20).ToArray();
        state.LastNetworkRunStartedAtUtc = now;
        foreach (var baseline in selected)
        {
            state.Results.RemoveAll(entry => entry.AppId == baseline.AppId);
            state.Results.Add(new HubcapCheckStateEntry
            {
                AppId = baseline.AppId, GameName = baseline.GameName, BaselineIdentity = baselineIdentities[baseline.AppId],
                CredentialIdentity = identity, Kind = HubcapPackageChangeKind.Unknown, CheckedAtUtc = now
            });
        }
        // The complete bounded run is reserved durably before its first metadata request.
        await _store.SaveAsync(state).ConfigureAwait(false);
        HubcapPackageCheckStatus status;
        try
        {
            status = await CheckNetworkAsync(selected, state, key, identity, generation, runToken, callerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { status = CancellationStatus(generation, callerToken); }
        catch (Exception)
        {
            // Never persist raw provider bodies, exception diagnostics or credentials.
            status = HubcapPackageCheckStatus.Unavailable;
        }
        if (generation != Volatile.Read(ref _generation) || status == HubcapPackageCheckStatus.CredentialChanged)
        {
            state.Results.Clear();
            state.AuthenticationDeniedCredentialIdentity = null;
            // Keep a global rate limit observed in old-key response headers, but discard old-key results.
            await _store.SaveAsync(state).ConfigureAwait(false);
            return new HubcapPackageCheckReport(HubcapPackageCheckStatus.CredentialChanged, Array.Empty<HubcapPackageChangeResult>(), NextCheck(state));
        }
        if (callerToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) status = HubcapPackageCheckStatus.Cancelled;
        await _store.SaveAsync(state).ConfigureAwait(false);
        return FromState(status, state);
    }

    private static HubcapManualCheckReport ManualReport(
        HubcapPackageCheckStatus status,
        int? totalTracked,
        IReadOnlyList<HubcapPackageChangeResult>? observations = null,
        DateTimeOffset? retryAtUtc = null) =>
        new(status, totalTracked, observations?.ToArray() ?? Array.Empty<HubcapPackageChangeResult>(), retryAtUtc);

    private HubcapManualCheckReport ManualFailureReport(
        long generation,
        HubcapPackageCheckStatus status,
        int? totalTracked,
        IReadOnlyList<HubcapPackageChangeResult> observations) =>
        generation != Volatile.Read(ref _generation) || status == HubcapPackageCheckStatus.CredentialChanged
            ? ManualReport(HubcapPackageCheckStatus.CredentialChanged, totalTracked)
            : ManualReport(status, totalTracked, observations);

    private static HubcapPackageChangeResult ToChangeResult(HubcapCheckStateEntry entry) =>
        new(entry.AppId, entry.GameName, entry.Kind, entry.CheckedAtUtc, entry.Differences);

    private static HubcapCheckStateEntry CopyEntry(HubcapCheckStateEntry entry) => new()
    {
        AppId = entry.AppId,
        GameName = entry.GameName,
        BaselineIdentity = entry.BaselineIdentity,
        CredentialIdentity = entry.CredentialIdentity,
        Kind = entry.Kind,
        Differences = entry.Differences,
        CheckedAtUtc = entry.CheckedAtUtc
    };

    private async Task<HubcapPackageCheckStatus> CheckNetworkAsync(
        IReadOnlyList<HubcapImportBaseline> selected, HubcapCheckStateDocument state, string key, string identity,
        long generation, CancellationToken token, CancellationToken callerToken,
        bool bypassLibraryCache = false, Action<HubcapImportBaseline>? onObserved = null)
    {
        var ids = selected.Select(baseline => baseline.AppId).ToArray();
        var games = new Dictionary<string, HubcapCatalogGame>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        for (var pageIndex = 0; pageIndex < 2; pageIndex++)
        {
            EnsureCurrent(generation, token);
            if (ObserveSharedBlock(state, identity) is { } block) return block;
            var page = bypassLibraryCache
                ? await _catalog.FindByAppIdsAsync(ids, token, offset, bypassCacheRead: true).ConfigureAwait(false)
                : await _catalog.FindByAppIdsAsync(ids, token, offset).ConfigureAwait(false);
            if (page.Status != HubcapCatalogQueryStatus.Success)
            {
                switch (page.Status)
                {
                    case HubcapCatalogQueryStatus.AuthenticationFailed:
                        state.AuthenticationDeniedCredentialIdentity = identity;
                        return HubcapPackageCheckStatus.AuthenticationFailed;
                    case HubcapCatalogQueryStatus.RateLimited:
                        SetRateLimit(state, page.RetryAt ?? _clock.GetUtcNow().AddMinutes(1));
                        return HubcapPackageCheckStatus.RateLimited;
                    case HubcapCatalogQueryStatus.CredentialChanged: return HubcapPackageCheckStatus.CredentialChanged;
                    case HubcapCatalogQueryStatus.Cancelled: return CancellationStatus(generation, callerToken);
                    case HubcapCatalogQueryStatus.MissingCredential: return HubcapPackageCheckStatus.MissingCredential;
                    case HubcapCatalogQueryStatus.CredentialUnavailable: return HubcapPackageCheckStatus.CredentialUnavailable;
                    default: return HubcapPackageCheckStatus.Unavailable;
                }
            }
            foreach (var game in page.Games)
            {
                if (!ids.Contains(game.AppId, StringComparer.Ordinal)) return HubcapPackageCheckStatus.Unavailable;
                if (!games.TryAdd(game.AppId, game)) ambiguous.Add(game.AppId);
            }
            if (page.NextOffset is not { } next) break;
            if (next <= offset) return HubcapPackageCheckStatus.Unavailable;
            offset = next;
        }
        foreach (var appId in ambiguous) games.Remove(appId);
        foreach (var baseline in selected)
        {
            EnsureCurrent(generation, token);
            if (ObserveSharedBlock(state, identity) is { } block) return block;
            var entry = state.Results!.Single(result => result.AppId == baseline.AppId);
            if (!games.TryGetValue(baseline.AppId, out var game))
            {
                onObserved?.Invoke(baseline);
                continue;
            }
            if (game.ManifestAvailable == false)
            {
                entry.Kind = HubcapPackageChangeKind.Unavailable;
                onObserved?.Invoke(baseline);
                continue;
            }
            using var timeout = new CancellationTokenSource(RequestTimeout, _clock);
            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://hubcapmanifest.com/api/v1/manifest/{baseline.AppId}/contents");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await _http.GetClientWithoutRedirects("hubcap-package-check", RequestTimeout)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCancellation.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                SetRateLimit(state, _cooldown.ObserveRateLimit(response, _clock.GetUtcNow()));
                return HubcapPackageCheckStatus.RateLimited;
            }
            EnsureCurrent(generation, token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                state.AuthenticationDeniedCredentialIdentity = identity;
                return HubcapPackageCheckStatus.AuthenticationFailed;
            }
            if (!response.IsSuccessStatusCode) return HubcapPackageCheckStatus.Unavailable;
            await using var stream = await response.Content.ReadAsStreamAsync(requestCancellation.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: requestCancellation.Token).ConfigureAwait(false);
            EnsureCurrent(generation, token);
            (entry.Kind, entry.Differences) = Compare(baseline, game, json.RootElement);
            entry.CheckedAtUtc = _clock.GetUtcNow();
            onObserved?.Invoke(baseline);
        }
        return HubcapPackageCheckStatus.Completed;
    }

    private HubcapPackageCheckStatus? ObserveSharedBlock(HubcapCheckStateDocument state, string identity)
    {
        if (state.RateLimitUntilUtc is { } persistedRetryAt)
            _cooldown.Observe(persistedRetryAt);
        var block = _blocks.GetAcquisitionBlock();
        if (block?.Status == HubcapAcquisitionStatus.AuthenticationFailed)
        {
            state.AuthenticationDeniedCredentialIdentity = identity;
            return HubcapPackageCheckStatus.AuthenticationFailed;
        }
        if (block?.Status == HubcapAcquisitionStatus.RateLimited)
        {
            SetRateLimit(state, block.RetryAt ?? _clock.GetUtcNow().AddMinutes(1));
            return HubcapPackageCheckStatus.RateLimited;
        }
        if (_cooldown.GetRetryAt(_clock.GetUtcNow()) is { } retryAt)
        {
            SetRateLimit(state, retryAt);
            return HubcapPackageCheckStatus.RateLimited;
        }
        return null;
    }

    private void SetRateLimit(HubcapCheckStateDocument state, DateTimeOffset retryAt)
    {
        if (state.RateLimitUntilUtc is not { } prior || retryAt > prior) state.RateLimitUntilUtc = retryAt;
        _cooldown.Observe(retryAt);
    }

    private void EnsureCurrent(long generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (generation != Volatile.Read(ref _generation) || Volatile.Read(ref _disposed) != 0)
            throw new OperationCanceledException(token);
    }

    private HubcapPackageCheckStatus CancellationStatus(long generation, CancellationToken callerToken) =>
        generation != Volatile.Read(ref _generation) ? HubcapPackageCheckStatus.CredentialChanged :
        callerToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 ? HubcapPackageCheckStatus.Cancelled : HubcapPackageCheckStatus.Unavailable;

    private void OnCredentialChanged()
    {
        Interlocked.Increment(ref _generation);
        CancelActive();
    }

    private void CancelActive()
    {
        try { Volatile.Read(ref _activeRun)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static (HubcapPackageChangeKind, HubcapPackageDifference) Compare(HubcapImportBaseline baseline, HubcapCatalogGame game, JsonElement root)
    {
        var metadata = baseline.UpstreamMetadata;
        var differences = (metadata.ManifestSize.HasValue && game.ManifestSize.HasValue && metadata.ManifestSize != game.ManifestSize)
            || DifferentKnownStrings(metadata.ManifestUpdated, game.ManifestUpdated)
            || DifferentKnownStrings(metadata.UploadedDate, game.UploadedDate)
                ? HubcapPackageDifference.Metadata : HubcapPackageDifference.None;
        var complete = metadata.ManifestSize.HasValue && game.ManifestSize.HasValue &&
            !string.IsNullOrWhiteSpace(metadata.ManifestUpdated) && !string.IsNullOrWhiteSpace(game.ManifestUpdated) &&
            !string.IsNullOrWhiteSpace(metadata.UploadedDate) && !string.IsNullOrWhiteSpace(game.UploadedDate);
        var validInventory = false;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("app_id", out var appId) && ReadId(appId) == baseline.AppId &&
            root.TryGetProperty("zip_exists", out var exists) && exists.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            if (!exists.GetBoolean()) return (HubcapPackageChangeKind.Unavailable, HubcapPackageDifference.None);
            long bytes = 0;
            var validSize = root.TryGetProperty("file_size", out var size) && size.ValueKind == JsonValueKind.Number &&
                size.TryGetInt64(out bytes) && bytes >= 0;
            var modified = OptionalString(root, "last_modified");
            complete &= validSize && !string.IsNullOrWhiteSpace(modified);
            if ((metadata.ManifestSize.HasValue && validSize && bytes != metadata.ManifestSize)
                || DifferentKnownStrings(metadata.ManifestUpdated, modified))
                differences |= HubcapPackageDifference.Metadata;
            if (TryInventory(root, out var inventory))
            {
                validInventory = true;
                var imported = baseline.ImportedInventory.ToDictionary(depot => depot.DepotId, StringComparer.Ordinal);
                var current = inventory.ToDictionary(depot => depot.DepotId, StringComparer.Ordinal);
                if (current.Keys.Except(imported.Keys, StringComparer.Ordinal).Any()) differences |= HubcapPackageDifference.DepotsAdded;
                if (imported.Keys.Except(current.Keys, StringComparer.Ordinal).Any()) differences |= HubcapPackageDifference.DepotsRemoved;
                if (current.Any(pair => imported.TryGetValue(pair.Key, out var old) && old.ManifestId != pair.Value.ManifestId))
                    differences |= HubcapPackageDifference.ManifestIds;
            }
        }
        return (differences != HubcapPackageDifference.None ? HubcapPackageChangeKind.Changed :
            complete && validInventory ? HubcapPackageChangeKind.NoObservedChange : HubcapPackageChangeKind.Unknown, differences);
    }

    private static bool TryInventory(JsonElement root, out IReadOnlyList<HubcapImportedDepot> inventory)
    {
        inventory = Array.Empty<HubcapImportedDepot>();
        if (!root.TryGetProperty("manifest_count", out var count) || count.ValueKind != JsonValueKind.Number ||
            !count.TryGetInt32(out var length) || length < 0 ||
            !root.TryGetProperty("manifests", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != length)
            return false;
        var depots = new HashSet<string>(StringComparer.Ordinal);
        var parsed = new List<HubcapImportedDepot>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("depot_id", out var depotValue) ||
                !row.TryGetProperty("manifest_id", out var manifestValue)) return false;
            var depot = ReadId(depotValue);
            var manifest = ReadId(manifestValue);
            var filename = OptionalString(row, "filename");
            if (depot is null || manifest is null || filename != $"{depot}_{manifest}.manifest" || !depots.Add(depot)) return false;
            parsed.Add(new HubcapImportedDepot(depot, manifest, filename));
        }
        inventory = parsed;
        return true;
    }

    private static string? ReadId(JsonElement element)
    {
        var value = element.ValueKind == JsonValueKind.String ? element.GetString() :
            element.ValueKind == JsonValueKind.Number ? element.GetRawText() : null;
        return !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit) && value.Any(character => character != '0') ? value : null;
    }

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool DifferentKnownStrings(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) && first != second;
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string BaselineIdentity(HubcapImportBaseline baseline) => Digest(JsonSerializer.Serialize(baseline));
    private static HubcapPackageCheckReport Report(HubcapPackageCheckStatus status) => new(status, Array.Empty<HubcapPackageChangeResult>());
    private static DateTimeOffset? NextCheck(HubcapCheckStateDocument state)
    {
        var next = state.LastNetworkRunStartedAtUtc + Freshness;
        return state.RateLimitUntilUtc is { } rate && (!next.HasValue || rate > next) ? rate : next;
    }
    private static HubcapPackageCheckReport FromState(HubcapPackageCheckStatus status, HubcapCheckStateDocument state) => new(status,
        state.Results!.Select(entry => new HubcapPackageChangeResult(entry.AppId, entry.GameName, entry.Kind, entry.CheckedAtUtc, entry.Differences)).ToArray(), NextCheck(state));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _credentials.CredentialChanged -= OnCredentialChanged;
        CancelActive();
    }
}
