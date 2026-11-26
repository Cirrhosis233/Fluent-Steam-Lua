using System.Net.Http;

namespace SteamLuaManager.Services;

// A provider rate limit applies to new requests from any Hubcap entry point.
public sealed class HubcapRequestCooldown
{
    private static readonly TimeSpan FallbackDelay = TimeSpan.FromMinutes(1);
    private readonly object _sync = new();
    private DateTimeOffset _retryAtUtc = DateTimeOffset.MinValue;

    public DateTimeOffset? GetRetryAt(DateTimeOffset now)
    {
        lock (_sync)
            return now < _retryAtUtc ? _retryAtUtc : null;
    }

    public DateTimeOffset Observe(DateTimeOffset retryAtUtc)
    {
        lock (_sync)
        {
            if (retryAtUtc > _retryAtUtc)
                _retryAtUtc = retryAtUtc;
            return _retryAtUtc;
        }
    }

    public DateTimeOffset ObserveRateLimit(HttpResponseMessage response, DateTimeOffset now)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta >= TimeSpan.Zero)
            return Observe(AddDelay(now, delta));
        if (retryAfter?.Date is { } date)
            return Observe(date > now ? date : now);
        return Observe(AddDelay(now, FallbackDelay));
    }

    private static DateTimeOffset AddDelay(DateTimeOffset now, TimeSpan delay) =>
        delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now.ToUniversalTime() + delay;
}
