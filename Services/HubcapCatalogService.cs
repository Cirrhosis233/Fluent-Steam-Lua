using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SteamLuaManager.Services;

public enum HubcapCatalogQueryStatus
{
    Success,
    InvalidQuery,
    MissingCredential,
    CredentialUnavailable,
    AuthenticationFailed,
    RateLimited,
    Unavailable,
    InvalidResponse,
    RequestBudgetReached,
    CredentialChanged,
    Cancelled
}

public sealed record HubcapCatalogGame(
    string AppId,
    string Name,
    string? HeaderImage,
    string? UploadedDate,
    bool? ManifestAvailable,
    long? ManifestSize,
    string? ManifestUpdated,
    string? AppType,
    DateTimeOffset? ObservedAtUtc = null);

public sealed record HubcapCatalogQueryResult(
    HubcapCatalogQueryStatus Status,
    IReadOnlyList<HubcapCatalogGame> Games,
    bool IsComplete,
    bool FromCache = false,
    DateTimeOffset? RetryAt = null,
    int? NextOffset = null);

public interface IHubcapCatalogService
{
    Task<HubcapCatalogQueryResult> SearchByNameAsync(string name, CancellationToken cancellationToken = default, int offset = 0);
    Task<HubcapCatalogQueryResult> FindByAppIdAsync(string appId, CancellationToken cancellationToken = default, int offset = 0);
    Task<HubcapCatalogQueryResult> FindByAppIdsAsync(IReadOnlyList<string> appIds, CancellationToken cancellationToken = default, int offset = 0);
    Task<HubcapCatalogQueryResult> FindByAppIdsAsync(IReadOnlyList<string> appIds, CancellationToken cancellationToken, int offset, bool bypassCacheRead);
}

public sealed class HubcapCatalogService : IHubcapCatalogService, IHubcapAcquisitionBlockSource, IDisposable
{
    private const string ApiOrigin = "https://hubcapmanifest.com";
    private const string ClientName = "hubcap-catalog";
    private const int PageSize = 100;
    private const int MaxCacheEntries = 64;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(2);

    private readonly IHubcapCredentialStore _credentialStore;
    private readonly IHttpClientProvider _httpClientProvider;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly Dictionary<QueryCacheKey, CacheEntry> _cache = new();
    private readonly HubcapRequestCooldown _cooldown;
    private bool _authenticationDenied;
    private long _credentialGeneration;
    private long _cacheAccessSequence;
    private bool _disposed;

    private readonly record struct QueryCacheKey(string FilterName, string FilterValue, int Offset);
    private sealed record CacheEntry(HubcapCatalogQueryResult Result, DateTimeOffset ExpiresAt, long LastAccess);

    public HubcapCatalogService(
        IHubcapCredentialStore credentialStore,
        IHttpClientProvider httpClientProvider,
        TimeProvider? timeProvider = null,
        HubcapRequestCooldown? cooldown = null)
    {
        _credentialStore = credentialStore;
        _httpClientProvider = httpClientProvider;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cooldown = cooldown ?? new HubcapRequestCooldown();
        _credentialStore.CredentialChanged += OnCredentialChanged;
    }

    public HubcapAcquisitionBlock? GetAcquisitionBlock()
    {
        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            if (_authenticationDenied)
                return new HubcapAcquisitionBlock(HubcapAcquisitionStatus.AuthenticationFailed);
            if (_cooldown.GetRetryAt(now) is { } retryAt)
                return new HubcapAcquisitionBlock(HubcapAcquisitionStatus.RateLimited, retryAt);
            return null;
        }
    }

    public Task<HubcapCatalogQueryResult> SearchByNameAsync(
        string name,
        CancellationToken cancellationToken = default,
        int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(name) || offset < 0)
            return Task.FromResult(Result(HubcapCatalogQueryStatus.InvalidQuery));

        return QueryAsync("search", name.Trim(), offset, cancellationToken);
    }

    public Task<HubcapCatalogQueryResult> FindByAppIdAsync(
        string appId,
        CancellationToken cancellationToken = default,
        int offset = 0)
    {
        var normalizedAppId = appId?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedAppId) || normalizedAppId.Any(c => !char.IsAsciiDigit(c)) || offset < 0)
            return Task.FromResult(Result(HubcapCatalogQueryStatus.InvalidQuery));

        return QueryAsync("app_ids", normalizedAppId, offset, cancellationToken);
    }

    public Task<HubcapCatalogQueryResult> FindByAppIdsAsync(
        IReadOnlyList<string> appIds,
        CancellationToken cancellationToken = default,
        int offset = 0) =>
        FindByAppIdsAsync(appIds, cancellationToken, offset, bypassCacheRead: false);

    public Task<HubcapCatalogQueryResult> FindByAppIdsAsync(
        IReadOnlyList<string> appIds,
        CancellationToken cancellationToken,
        int offset,
        bool bypassCacheRead)
    {
        if (appIds is null || appIds.Count is < 1 or > 20 || offset < 0)
            return Task.FromResult(Result(HubcapCatalogQueryStatus.InvalidQuery));

        var normalizedAppIds = new string[appIds.Count];
        for (var index = 0; index < appIds.Count; index++)
        {
            var appId = appIds[index]?.Trim();
            if (string.IsNullOrWhiteSpace(appId) || appId.Any(c => !char.IsAsciiDigit(c)))
                return Task.FromResult(Result(HubcapCatalogQueryStatus.InvalidQuery));
            normalizedAppIds[index] = appId;
        }

        if (normalizedAppIds.Distinct(StringComparer.Ordinal).Count() != normalizedAppIds.Length)
            return Task.FromResult(Result(HubcapCatalogQueryStatus.InvalidQuery));

        var requestedAppIds = normalizedAppIds.ToHashSet(StringComparer.Ordinal);
        return QueryAsync("app_ids", string.Join(",", normalizedAppIds), offset, cancellationToken, requestedAppIds, bypassCacheRead);
    }

    private async Task<HubcapCatalogQueryResult> QueryAsync(
        string filterName,
        string filterValue,
        int offset,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? requestedAppIds = null,
        bool bypassCacheRead = false)
    {
        if (cancellationToken.IsCancellationRequested)
            return Result(HubcapCatalogQueryStatus.Cancelled);

        try
        {
            await _requestGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result(HubcapCatalogQueryStatus.Cancelled);
        }

        try
        {
            var credentialGeneration = Volatile.Read(ref _credentialGeneration);
            var key = _credentialStore.LoadKey();
            if (string.IsNullOrWhiteSpace(key))
                return Result(_credentialStore.HasSavedKey
                    ? HubcapCatalogQueryStatus.CredentialUnavailable
                    : HubcapCatalogQueryStatus.MissingCredential);
            if (credentialGeneration != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapCatalogQueryStatus.CredentialChanged);

            var cacheKey = new QueryCacheKey(filterName, filterValue, offset);
            if (!bypassCacheRead && TryGetCached(cacheKey, out var cached))
                return credentialGeneration == Volatile.Read(ref _credentialGeneration)
                    ? cached
                    : Result(HubcapCatalogQueryStatus.CredentialChanged);

            if (_cooldown.GetRetryAt(_timeProvider.GetUtcNow()) is { } until)
                return new HubcapCatalogQueryResult(HubcapCatalogQueryStatus.RateLimited, [], false, RetryAt: until);

            if (credentialGeneration != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapCatalogQueryStatus.CredentialChanged);

            var client = _httpClientProvider.GetClientWithoutRedirects(
                ClientName,
                RequestTimeout,
                static c => c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json")));
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildLibraryUrl(filterName, filterValue, offset));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            // Bound the response body as well as the headers.
            using var deadline = new CancellationTokenSource(RequestTimeout, _timeProvider);
            using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCancellation.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAt = _cooldown.ObserveRateLimit(response, _timeProvider.GetUtcNow());
                if (credentialGeneration != Volatile.Read(ref _credentialGeneration))
                    return Result(HubcapCatalogQueryStatus.CredentialChanged);
                return new HubcapCatalogQueryResult(
                    HubcapCatalogQueryStatus.RateLimited,
                    Array.Empty<HubcapCatalogGame>(),
                    false,
                    RetryAt: retryAt);
            }
            if (credentialGeneration != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapCatalogQueryStatus.CredentialChanged);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                RecordAuthenticationDenial(credentialGeneration);
                ClearCache();
                return Result(HubcapCatalogQueryStatus.AuthenticationFailed);
            }
            if (!response.IsSuccessStatusCode)
                return Result(HubcapCatalogQueryStatus.Unavailable);

            var json = await response.Content.ReadAsStringAsync(requestCancellation.Token);
            requestCancellation.Token.ThrowIfCancellationRequested();
            if (credentialGeneration != Volatile.Read(ref _credentialGeneration))
                return Result(HubcapCatalogQueryStatus.CredentialChanged);
            if (!TryParsePage(json, offset, out var games, out var totalCount, out _))
                return Result(HubcapCatalogQueryStatus.InvalidResponse);
            if (filterName == "app_ids" && (requestedAppIds is null
                    ? games.Any(game => !StringComparer.Ordinal.Equals(game.AppId, filterValue))
                    : games.Any(game => !requestedAppIds.Contains(game.AppId))))
                return Result(HubcapCatalogQueryStatus.InvalidResponse);

            int? nextOffset = null;
            if (games.Count > 0)
            {
                if (offset > int.MaxValue - games.Count)
                    return Result(HubcapCatalogQueryStatus.InvalidResponse);

                var progressedOffset = offset + games.Count;
                if (progressedOffset <= offset)
                    return Result(HubcapCatalogQueryStatus.InvalidResponse);
                if (progressedOffset < totalCount)
                    nextOffset = progressedOffset;
            }

            var observedAtUtc = _timeProvider.GetUtcNow();
            games = games
                .Select(game => game with { ObservedAtUtc = observedAtUtc })
                .ToArray();

            var result = new HubcapCatalogQueryResult(
                HubcapCatalogQueryStatus.Success,
                games,
                IsComplete: nextOffset is null,
                NextOffset: nextOffset);
            CacheResult(cacheKey, result, _timeProvider.GetUtcNow(), credentialGeneration);
            return credentialGeneration == Volatile.Read(ref _credentialGeneration)
                ? result
                : Result(HubcapCatalogQueryStatus.CredentialChanged);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result(HubcapCatalogQueryStatus.Cancelled);
        }
        catch (OperationCanceledException)
        {
            return Result(HubcapCatalogQueryStatus.Unavailable);
        }
        catch (HttpRequestException)
        {
            return Result(HubcapCatalogQueryStatus.Unavailable);
        }
        catch (JsonException)
        {
            return Result(HubcapCatalogQueryStatus.InvalidResponse);
        }
        catch (NotSupportedException)
        {
            return Result(HubcapCatalogQueryStatus.Unavailable);
        }
        catch (IOException)
        {
            return Result(HubcapCatalogQueryStatus.Unavailable);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private bool TryGetCached(QueryCacheKey key, out HubcapCatalogQueryResult result)
    {
        var now = _timeProvider.GetUtcNow();
        lock (_stateLock)
        {
            if (!_cache.TryGetValue(key, out var entry))
            {
                result = null!;
                return false;
            }

            if (now >= entry.ExpiresAt)
            {
                _cache.Remove(key);
                result = null!;
                return false;
            }

            _cache[key] = entry with { LastAccess = ++_cacheAccessSequence };
            result = entry.Result with { FromCache = true };
            return true;
        }
    }

    private void CacheResult(QueryCacheKey key, HubcapCatalogQueryResult result, DateTimeOffset now, long expectedCredentialGeneration)
    {
        lock (_stateLock)
        {
            if (_credentialGeneration != expectedCredentialGeneration)
                return;

            foreach (var expired in _cache.Where(pair => now >= pair.Value.ExpiresAt).Select(pair => pair.Key).ToArray())
                _cache.Remove(expired);

            if (!_cache.ContainsKey(key) && _cache.Count >= MaxCacheEntries)
            {
                var leastRecentlyUsed = _cache.MinBy(pair => pair.Value.LastAccess).Key;
                _cache.Remove(leastRecentlyUsed);
            }

            _cache[key] = new CacheEntry(result, now + CacheLifetime, ++_cacheAccessSequence);
        }
    }

    private void RecordAuthenticationDenial(long expectedCredentialGeneration)
    {
        lock (_stateLock)
        {
            if (_credentialGeneration == expectedCredentialGeneration)
                _authenticationDenied = true;
        }
    }

    private void OnCredentialChanged()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _credentialGeneration);
            _cache.Clear();
            _authenticationDenied = false;
        }
    }

    private void ClearCache()
    {
        lock (_stateLock)
            _cache.Clear();
    }

    private static string BuildLibraryUrl(string filterName, string filterValue, int offset) =>
        $"{ApiOrigin}/api/v1/library?{filterName}={Uri.EscapeDataString(filterValue)}&limit={PageSize.ToString(CultureInfo.InvariantCulture)}&offset={offset.ToString(CultureInfo.InvariantCulture)}&include_dlc=false&sort_by=name";

    private static bool TryParsePage(
        string json,
        int expectedOffset,
        out IReadOnlyList<HubcapCatalogGame> games,
        out long totalCount,
        out int pageLimit)
    {
        games = Array.Empty<HubcapCatalogGame>();
        totalCount = 0;
        pageLimit = 0;

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetPropertyString(root, "status", out var status) || !string.Equals(status, "success", StringComparison.OrdinalIgnoreCase) ||
            !TryGetNonNegativeInt64(root, "total_count", out totalCount) ||
            !TryGetInt32(root, "limit", out pageLimit) || pageLimit is <= 0 or > PageSize ||
            !TryGetInt32(root, "offset", out var offset) || offset != expectedOffset ||
            !root.TryGetProperty("games", out var rows) || rows.ValueKind != JsonValueKind.Array ||
            rows.GetArrayLength() > pageLimit ||
            (rows.GetArrayLength() > 0 &&
             (offset >= totalCount || rows.GetArrayLength() > totalCount - offset)))
            return false;

        var parsed = new List<HubcapCatalogGame>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("game_id", out var idElement) || !TryGetStringSafeId(idElement, out var appId) ||
                !TryGetPropertyString(row, "game_name", out var name) || string.IsNullOrWhiteSpace(name))
                return false;

            parsed.Add(new HubcapCatalogGame(
                appId,
                name,
                GetOptionalString(row, "header_image"),
                GetOptionalString(row, "uploaded_date"),
                GetOptionalBoolean(row, "manifest_available"),
                GetOptionalNonNegativeInt64(row, "manifest_size"),
                GetOptionalString(row, "manifest_updated"),
                GetOptionalString(row, "app_type")));
        }

        games = parsed.AsReadOnly();
        return true;
    }

    private static bool TryGetStringSafeId(JsonElement element, out string value)
    {
        value = string.Empty;
        if (element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
            return value.Length > 0 && value.All(char.IsAsciiDigit);
        }

        // Preserve integer tokens exactly if the server encodes an ID numerically; never round through
        // floating point or accept exponent/decimal notation for an identity.
        if (element.ValueKind == JsonValueKind.Number)
        {
            var raw = element.GetRawText();
            if (raw.Length > 0 && raw.All(char.IsAsciiDigit))
            {
                value = raw;
                return true;
            }
        }

        return false;
    }

    private static bool TryGetPropertyString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString() ?? string.Empty;
        return true;
    }

    private static string? GetOptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool? GetOptionalBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : null;

    private static long? GetOptionalNonNegativeInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
        property.TryGetInt64(out var value) && value >= 0
            ? value
            : null;

    private static bool TryGetNonNegativeInt64(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
               property.TryGetInt64(out value) && value >= 0;
    }

    private static bool TryGetInt32(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
               property.TryGetInt32(out value);
    }

    private static HubcapCatalogQueryResult Result(HubcapCatalogQueryStatus status) =>
        new(status, Array.Empty<HubcapCatalogGame>(), false);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _credentialStore.CredentialChanged -= OnCredentialChanged;
        _requestGate.Dispose();
    }
}
