using Microsoft.Extensions.Options;
using UrlShortener.Application.Common;

namespace UrlShortener.Application.Redirects;

/// <summary>
/// TTL precedence (first match wins):
///  1. Remaining link lifetime caps every positive TTL (no layer can serve past expires_at).
///  2. Expired or inactive entries use the inactive TTL (they are terminal).
///  3. Authoritative misses use the short negative TTL.
///  4. Otherwise the layer's positive TTL, with ±jitter to avoid synchronized expiry.
/// </summary>
public sealed class CacheTtlPolicy(IOptions<CacheOptions> options)
{
    private readonly CacheOptions _o = options.Value;

    public TimeSpan ForRedis(CachedLink entry, DateTimeOffset now) => entry.State switch
    {
        CachedState.Missing => Jitter(_o.RedisNegativeTtl),
        CachedState.Inactive => Jitter(_o.RedisInactiveTtl),
        _ when !entry.IsServable(now) => Jitter(_o.RedisInactiveTtl),
        _ => Cap(Jitter(_o.RedisPositiveTtl), entry, now),
    };

    public TimeSpan ForLocal(CachedLink entry, DateTimeOffset now) => entry.State switch
    {
        CachedState.Missing => _o.LocalNegativeTtl,
        CachedState.Inactive => _o.LocalTtl,
        _ when !entry.IsServable(now) => _o.LocalTtl,
        _ => Cap(_o.LocalTtl, entry, now),
    };

    /// <summary>Shared-cache (edge) lifetime for a 302. Zero means "do not cache at the edge".</summary>
    public TimeSpan ForEdge(DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        var ttl = _o.EdgeMaxTtl;
        if (expiresAt is { } e)
        {
            var remaining = e - now;
            if (remaining < ttl)
            {
                ttl = remaining;
            }
        }

        return ttl < TimeSpan.FromSeconds(1) ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Floor(ttl.TotalSeconds));
    }

    private static TimeSpan Cap(TimeSpan ttl, CachedLink entry, DateTimeOffset now)
    {
        if (entry.ExpiresAt is { } e)
        {
            var remaining = e - now;
            if (remaining < ttl)
            {
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
            }
        }

        return ttl;
    }

    private TimeSpan Jitter(TimeSpan baseTtl)
    {
        if (_o.TtlJitterRatio <= 0)
        {
            return baseTtl;
        }

        var factor = 1 + (Random.Shared.NextDouble() * 2 - 1) * _o.TtlJitterRatio;
        return TimeSpan.FromMilliseconds(Math.Max(1, baseTtl.TotalMilliseconds * factor));
    }
}
