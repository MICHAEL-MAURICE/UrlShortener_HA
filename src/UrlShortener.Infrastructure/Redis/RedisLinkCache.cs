using System.Globalization;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;
using StackExchange.Redis;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Application.Redirects;

namespace UrlShortener.Infrastructure.Redis;

/// <summary>
/// Regional cache-aside. Key: "{prefix}l:{code}" — the code is used verbatim (case preserved).
/// Value: "{version}|{A|M|I}|{expiresUnixMs or 0}|{long_url}".
/// Fills go through a Lua compare-and-set so an entry is never replaced by an older version: a stale
/// fill racing a disable cannot resurrect the link, and a lagging-replica "missing" read cannot evict
/// a freshly created link (version 1 &gt; 0).
/// Every call is wrapped in timeout + circuit breaker; failures surface as CacheUnavailableException.
/// </summary>
internal sealed class RedisLinkCache : ILinkCache
{
    private const string SetIfNotOlderScript = """
        local cur = redis.call('GET', KEYS[1])
        if cur then
          local sep = string.find(cur, '|', 1, true)
          if sep then
            local v = tonumber(string.sub(cur, 1, sep - 1))
            if v and v > tonumber(ARGV[1]) then return 0 end
          end
        end
        redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
        return 1
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly string _prefix;
    private readonly ResiliencePipeline _pipeline;

    public RedisLinkCache(IConnectionMultiplexer redis, IOptions<RedisOptions> options, RedisResilience resilience)
    {
        _redis = redis;
        _prefix = options.Value.KeyPrefix + "l:";
        _pipeline = resilience.Pipeline;
    }

    public async ValueTask<CachedLink?> GetAsync(string code)
    {
        var value = await Execute(async ct => await _redis.GetDatabase().StringGetAsync(_prefix + code).WaitAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
        return value.IsNullOrEmpty ? null : Decode(code, value.ToString());
    }

    public async ValueTask SetIfNotOlderAsync(CachedLink entry, TimeSpan ttl)
    {
        var px = Math.Max(1, (long)ttl.TotalMilliseconds);
        await Execute(async ct => await _redis.GetDatabase().ScriptEvaluateAsync(SetIfNotOlderScript,
            [(RedisKey)(_prefix + entry.Code)],
            [entry.Version, Encode(entry), px]).WaitAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
    }

    internal static string Encode(CachedLink e)
    {
        var state = e.State switch { CachedState.Active => 'A', CachedState.Missing => 'M', _ => 'I' };
        var exp = e.ExpiresAt?.ToUnixTimeMilliseconds() ?? 0;
        return string.Create(CultureInfo.InvariantCulture, $"{e.Version}|{state}|{exp}|{e.LongUrl}");
    }

    internal static CachedLink? Decode(string code, string raw)
    {
        var parts = raw.Split('|', 4);
        if (parts.Length != 4 || !long.TryParse(parts[0], CultureInfo.InvariantCulture, out var version) ||
            !long.TryParse(parts[2], CultureInfo.InvariantCulture, out var exp))
        {
            return null; // unreadable entry: treat as miss, the fill will overwrite it
        }

        var state = parts[1] switch { "A" => CachedState.Active, "M" => CachedState.Missing, _ => CachedState.Inactive };
        return new CachedLink(code, version, state, state == CachedState.Active ? parts[3] : null,
            exp == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(exp));
    }

    private async ValueTask<T> Execute<T>(Func<CancellationToken, ValueTask<T>> action)
    {
        try
        {
            return await _pipeline.ExecuteAsync(action).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RedisException or BrokenCircuitException or TimeoutRejectedException or OperationCanceledException or ObjectDisposedException)
        {
            throw new CacheUnavailableException("Redis unavailable", ex);
        }
    }
}

/// <summary>
/// Breaker + timeout for the redirect read path (cache reads/fills, 50 ms), and a separate one for the rate limiter
/// (write path, 250 ms). Originally shared: under write overload the limiter's timeouts opened the breaker for the
/// cache as well (observed at 400 creates/s).
/// </summary>
internal sealed class RedisResilience
{
    public RedisResilience(IOptions<RedisOptions> options)
    {
        var o = options.Value;
        Pipeline = Build(o, o.OperationTimeoutMs);
        LimiterPipeline = Build(o, o.RateLimiterTimeoutMs);
    }

    public ResiliencePipeline Pipeline { get; }

    public ResiliencePipeline LimiterPipeline { get; }

    private static ResiliencePipeline Build(RedisOptions o, int timeoutMs) =>
        new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = o.BreakerFailureRatio,
                MinimumThroughput = o.BreakerMinimumThroughput,
                SamplingDuration = TimeSpan.FromSeconds(10),
                BreakDuration = TimeSpan.FromSeconds(o.BreakerBreakSeconds),
                ShouldHandle = new PredicateBuilder().Handle<RedisException>().Handle<TimeoutRejectedException>(),
            })
            .AddTimeout(TimeSpan.FromMilliseconds(timeoutMs))
            .Build();
}
