using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using StackExchange.Redis;
using UrlShortener.Application.Abstractions;

namespace UrlShortener.Infrastructure.Redis;

/// <summary>
/// Distributed sliding-window limiter (two fixed windows, weighted) — one atomic Lua call, O(1)
/// memory per bucket, shared by all replicas. If Redis is unavailable the limiter degrades to a
/// per-instance window with the same limit (more permissive by the replica count; counted in metrics)
/// rather than blocking all creation.
/// </summary>
internal sealed class RedisRateLimiter(
    IConnectionMultiplexer redis,
    IOptions<RedisOptions> options,
    RedisResilience resilience,
    TimeProvider time,
    ILogger<RedisRateLimiter> logger) : IRateLimiter
{
    private const string Script = """
        local limit = tonumber(ARGV[1])
        local window = tonumber(ARGV[2])
        local elapsed = tonumber(ARGV[3])
        local cur = tonumber(redis.call('GET', KEYS[1]) or '0')
        local prev = tonumber(redis.call('GET', KEYS[2]) or '0')
        local est = prev * ((window - elapsed) / window) + cur
        if est + 1 > limit then
          return {0, cur, prev}
        end
        cur = redis.call('INCR', KEYS[1])
        redis.call('PEXPIRE', KEYS[1], window * 2)
        return {1, cur, prev}
        """;

    private readonly ConcurrentDictionary<string, (long Window, int Count)> _fallback = new();
    private readonly UrlShortener.Application.Common.LogThrottle _warning = new(TimeSpan.FromSeconds(5));

    public async ValueTask<RateLimitDecision> AcquireAsync(string bucket, int limit, TimeSpan window, CancellationToken ct)
    {
        var windowMs = (long)window.TotalMilliseconds;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var index = nowMs / windowMs;
        var elapsed = nowMs - index * windowMs;
        var tag = "{" + options.Value.KeyPrefix + "rl:" + bucket + "}";
        try
        {
            var result = (RedisResult[])(await resilience.LimiterPipeline.ExecuteAsync(async token =>
                await redis.GetDatabase().ScriptEvaluateAsync(Script, [(RedisKey)$"{tag}:{index}", (RedisKey)$"{tag}:{index - 1}"],
                    [limit, windowMs, elapsed]).WaitAsync(token).ConfigureAwait(false), ct).ConfigureAwait(false))!;
            var allowed = (int)result[0] == 1;
            var cur = (long)result[1];
            var prev = (long)result[2];
            var estimate = prev * ((double)(windowMs - elapsed) / windowMs) + cur;
            return allowed
                ? new RateLimitDecision(true, limit, (int)Math.Max(0, Math.Floor(limit - estimate)), null)
                : new RateLimitDecision(false, limit, 0, RetryAfter(limit, cur, prev, windowMs, elapsed));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (_warning.TryEnter(out var suppressed))
            {
                logger.LogWarning("Distributed rate limiter unavailable ({Error}); using per-instance fallback ({Suppressed} similar suppressed)", ex.GetType().Name, suppressed);
            }

            var entry = _fallback.AddOrUpdate(bucket, (index, 1), (_, e) => e.Window == index ? (index, e.Count + 1) : (index, 1));
            return entry.Count <= limit
                ? new RateLimitDecision(true, limit, limit - entry.Count, null)
                : new RateLimitDecision(false, limit, 0, TimeSpan.FromMilliseconds(windowMs - elapsed));
        }
    }

    /// <summary>Smallest wait after which one more request fits, assuming no other requests arrive.</summary>
    internal static TimeSpan RetryAfter(int limit, long cur, long prev, long windowMs, long elapsed)
    {
        double waitMs;
        var headroom = limit - 1 - cur;
        if (headroom >= 0 && prev > 0)
        {
            // Still inside this window: wait until the previous window's weight has decayed enough.
            waitMs = (windowMs - elapsed) - windowMs * (double)headroom / prev;
        }
        else
        {
            // Must wait for the next window, then for the current count's weight to decay.
            var nextWait = cur > 0 ? windowMs * (1 - (double)(limit - 1) / cur) : 0;
            waitMs = (windowMs - elapsed) + Math.Max(0, nextWait);
        }

        return TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling(waitMs / 1000)));
    }
}
