using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;

namespace UrlShortener.Application.Redirects;

/// <summary>
/// Optional in-process L1 for hot keys. Bounded three ways: entry count (LRU-ish compaction by
/// MemoryCache), short TTL (default 5 s, capped by link lifetime), and admission — a key is only
/// cached after it was requested HotKeyThreshold times within HotKeyWindow, so a scan of random
/// codes cannot flush the hot set. The frequency tracker itself is size-capped and reset every window.
/// Writes are version-fenced under a striped lock so a slow fill can never overwrite a newer
/// invalidation tombstone.
/// </summary>
public sealed class HotKeyCache : IDisposable
{
    private const int Stripes = 64;
    private readonly CacheOptions _o;
    private readonly TimeProvider _time;
    private readonly AppMetrics _metrics;
    private readonly MemoryCache _cache;
    private readonly object[] _locks = Enumerable.Range(0, Stripes).Select(_ => new object()).ToArray();
    private ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private long _windowStartTicks;

    public HotKeyCache(IOptions<CacheOptions> options, TimeProvider time, AppMetrics metrics)
    {
        _o = options.Value;
        _time = time;
        _metrics = metrics;
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = _o.LocalMaxEntries, CompactionPercentage = 0.1, Clock = null });
        _windowStartTicks = time.GetUtcNow().UtcTicks;
    }

    public bool Enabled => _o.LocalEnabled;

    public int Count => _cache.Count;

    public bool TryGet(string code, out CachedLink entry)
    {
        if (Enabled && _cache.TryGetValue(code, out Slot? slot) && slot is not null && slot.ExpiresAt > _time.GetUtcNow())
        {
            entry = slot.Entry;
            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>Records an access and returns true when the key is hot enough to be admitted.</summary>
    public bool RecordAccess(string code)
    {
        if (!Enabled)
        {
            return false;
        }

        var now = _time.GetUtcNow().UtcTicks;
        var start = Interlocked.Read(ref _windowStartTicks);
        if (now - start > _o.HotKeyWindow.Ticks &&
            Interlocked.CompareExchange(ref _windowStartTicks, now, start) == start)
        {
            _counts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        }

        var counts = _counts;
        if (counts.Count >= _o.HotKeyTrackerMaxKeys && !counts.ContainsKey(code))
        {
            return false;
        }

        return counts.AddOrUpdate(code, 1, static (_, v) => v + 1) >= _o.HotKeyThreshold;
    }

    public void Admit(CachedLink entry, TimeSpan ttl)
    {
        if (!Enabled || ttl <= TimeSpan.Zero)
        {
            return;
        }

        lock (LockFor(entry.Code))
        {
            if (_cache.TryGetValue(entry.Code, out Slot? existing) && existing is not null &&
                existing.Entry.Version > entry.Version && existing.ExpiresAt > _time.GetUtcNow())
            {
                return; // never replace a newer state (e.g. a disable tombstone) with an older fill
            }

            Set(entry, ttl);
        }

        _metrics.HotKeyAdmissions.Add(1);
    }

    /// <summary>
    /// Applies a cross-instance invalidation. Activations evict (the next read refills from Redis);
    /// retirements install a versioned tombstone so in-flight stale fills are rejected.
    /// </summary>
    public void Apply(LinkInvalidation inv)
    {
        if (!Enabled)
        {
            return;
        }

        lock (LockFor(inv.Code))
        {
            if (inv.State == CachedState.Active)
            {
                _cache.Remove(inv.Code);
                return;
            }

            if (_cache.TryGetValue(inv.Code, out Slot? existing) && existing is not null && existing.Entry.Version > inv.Version)
            {
                return;
            }

            Set(new CachedLink(inv.Code, inv.Version, inv.State, null, null), _o.LocalTtl);
        }
    }

    /// <summary>Drops everything; used when the invalidation channel reconnects (messages may have been missed).</summary>
    public void Clear() => _cache.Clear();

    public void Dispose() => _cache.Dispose();

    private void Set(CachedLink entry, TimeSpan ttl) =>
        _cache.Set(entry.Code, new Slot(entry, _time.GetUtcNow() + ttl),
            new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = ttl });

    private object LockFor(string code) => _locks[(uint)StringComparer.Ordinal.GetHashCode(code) % Stripes];

    // The explicit ExpiresAt makes expiry honour the injected TimeProvider (tests use a fake clock).
    private sealed record Slot(CachedLink Entry, DateTimeOffset ExpiresAt);
}
