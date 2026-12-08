using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Codes;

namespace UrlShortener.Application.Redirects;

public enum ResolutionKind
{
    Redirect,
    NotFound,
    Unavailable,
}

public enum ResolutionLayer
{
    None,
    Local,
    Redis,
    Store,
}

public sealed record Resolution(ResolutionKind Kind, ResolutionLayer Layer, string Reason, string? LongUrl = null, DateTimeOffset? ExpiresAt = null);

/// <summary>
/// Redirect use case: L1 (hot keys) → Redis → DynamoDB, with request coalescing, version-fenced
/// fills, and backpressure on the store when Redis is bypassed.
///
/// Correctness rules:
///  * Status and expiry are evaluated on every serve, from whichever layer answered.
///  * An authoritative miss (store answered "no item", optionally after a consistent re-read) is 404.
///  * Any failure to obtain an authoritative answer is 503 — never 404 — so outages are not cached
///    or reported as dead links.
/// </summary>
public sealed class LinkResolver(
    HotKeyCache local,
    ILinkCache cache,
    ILinkStore store,
    CacheTtlPolicy ttl,
    IOptions<CacheOptions> options,
    TimeProvider time,
    AppMetrics metrics,
    ILogger<LinkResolver> logger)
{
    private readonly CacheOptions _o = options.Value;
    private readonly RequestCoalescer<LoadResult> _coalescer = new();
    private readonly SemaphoreSlim _storeBulkhead = new(options.Value.DataStoreMaxConcurrency);
    private readonly LogThrottle _storeWarning = new(TimeSpan.FromSeconds(5), time);

    public async ValueTask<Resolution> ResolveAsync(string code)
    {
        if (!ShortCodeRules.IsValidPathCode(code))
        {
            return Count(new Resolution(ResolutionKind.NotFound, ResolutionLayer.None, "malformed"));
        }

        // L1 first: a hit needs no hot-key bookkeeping (saves a ConcurrentDictionary update per request, which
        // contends on a single entry under viral traffic). Hotness only matters for admission after a miss.
        if (local.TryGet(code, out var l1))
        {
            metrics.CacheLookups.Add(1, TagLayerLocal, TagResultHit);
            return Count(Evaluate(l1, ResolutionLayer.Local));
        }

        var hot = local.RecordAccess(code);

        var task = _coalescer.RunAsync(code, () => LoadAsync(code), out var joined);
        if (joined)
        {
            metrics.CoalescedLookups.Add(1);
        }

        var result = await task.ConfigureAwait(false);
        if (result.Entry is null)
        {
            return Count(new Resolution(ResolutionKind.Unavailable, result.Layer, result.Reason));
        }

        if (hot)
        {
            local.Admit(result.Entry, ttl.ForLocal(result.Entry, time.GetUtcNow()));
        }

        return Count(Evaluate(result.Entry, result.Layer));
    }

    private Resolution Evaluate(CachedLink entry, ResolutionLayer layer)
    {
        var now = time.GetUtcNow();
        return entry.State switch
        {
            CachedState.Missing => new Resolution(ResolutionKind.NotFound, layer, "missing"),
            CachedState.Inactive => new Resolution(ResolutionKind.NotFound, layer, "inactive"),
            _ when !entry.IsServable(now) => new Resolution(ResolutionKind.NotFound, layer, "expired"),
            _ => new Resolution(ResolutionKind.Redirect, layer, "ok", entry.LongUrl, entry.ExpiresAt),
        };
    }

    private async Task<LoadResult> LoadAsync(string code)
    {
        using var budget = new CancellationTokenSource(_o.LookupBudget);
        var redisHealthy = _o.RedisEnabled;
        try
        {
            var cached = _o.RedisEnabled ? await cache.GetAsync(code).ConfigureAwait(false) : null;
            if (cached is not null)
            {
                metrics.CacheLookups.Add(1, new("layer", "redis"), new("result", "hit"));
                return new LoadResult(cached, ResolutionLayer.Redis, "ok");
            }

            if (_o.RedisEnabled)
            {
                metrics.CacheLookups.Add(1, new("layer", "redis"), new("result", "miss"));
            }
        }
        catch (CacheUnavailableException ex)
        {
            redisHealthy = false;
            metrics.CacheLookups.Add(1, new("layer", "redis"), new("result", "error"));
            logger.LogDebug(ex, "Redis unavailable; bypassing to the mapping store");
        }

        // Backpressure: when Redis is down every miss lands here. Bound concurrent store reads per
        // instance and shed the excess quickly (503) instead of queueing into a timeout spiral.
        if (!await _storeBulkhead.WaitAsync(_o.DataStoreQueueTimeout).ConfigureAwait(false))
        {
            metrics.BulkheadRejections.Add(1);
            return new LoadResult(null, ResolutionLayer.Store, "store_backpressure");
        }

        CachedLink entry;
        try
        {
            var sw = Stopwatch.StartNew();
            var mapping = await store.GetAsync(code, consistentRead: false, budget.Token).ConfigureAwait(false);
            if (mapping is null && _o.ConsistentReadOnMiss)
            {
                mapping = await store.GetAsync(code, consistentRead: true, budget.Token).ConfigureAwait(false);
            }

            metrics.DataStoreDuration.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "get"));
            entry = mapping is null ? CachedLink.Missing(code) : CachedLink.From(mapping);
        }
        catch (Exception ex) when (ex is DataStoreUnavailableException or OperationCanceledException)
        {
            if (_storeWarning.TryEnter(out var suppressed))
            {
                logger.LogWarning("Mapping store unavailable during lookup: {Error} ({Suppressed} similar warnings suppressed)", ex.GetType().Name, suppressed);
            }

            return new LoadResult(null, ResolutionLayer.Store, "store_unavailable");
        }
        finally
        {
            _storeBulkhead.Release();
        }

        if (redisHealthy)
        {
            try
            {
                await cache.SetIfNotOlderAsync(entry, ttl.ForRedis(entry, time.GetUtcNow())).ConfigureAwait(false);
            }
            catch (CacheUnavailableException)
            {
                // Fill is best effort; the answer is still authoritative.
            }
        }

        return new LoadResult(entry, ResolutionLayer.Store, "ok");
    }

    // Pre-built metric tags: no per-request enum.ToString()/ToLowerInvariant() allocations on the hot path.
    private static readonly KeyValuePair<string, object?> TagLayerLocal = new("layer", "local");
    private static readonly KeyValuePair<string, object?> TagResultHit = new("result", "hit");
    private static readonly KeyValuePair<string, object?>[] OutcomeTags =
        Enum.GetValues<ResolutionKind>().Select(k => new KeyValuePair<string, object?>("outcome", k.ToString().ToLowerInvariant())).ToArray();
    private static readonly KeyValuePair<string, object?>[] LayerTags =
        Enum.GetValues<ResolutionLayer>().Select(l => new KeyValuePair<string, object?>("layer", l.ToString().ToLowerInvariant())).ToArray();

    public static KeyValuePair<string, object?> OutcomeTag(ResolutionKind kind) => OutcomeTags[(int)kind];

    private Resolution Count(Resolution r)
    {
        metrics.RedirectRequests.Add(1, OutcomeTags[(int)r.Kind], LayerTags[(int)r.Layer]);
        return r;
    }

    private sealed record LoadResult(CachedLink? Entry, ResolutionLayer Layer, string Reason);
}
