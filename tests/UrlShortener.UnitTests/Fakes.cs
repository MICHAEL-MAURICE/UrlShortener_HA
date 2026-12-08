using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Abuse;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Application.Links;
using UrlShortener.Application.Redirects;
using UrlShortener.Domain.Analytics;
using UrlShortener.Domain.Codes;
using UrlShortener.Domain.Links;

namespace UrlShortener.UnitTests;

public sealed class InMemoryLinkStore : ILinkStore
{
    public readonly ConcurrentDictionary<string, LinkMapping> Items = new(StringComparer.Ordinal);
    public bool Fail;
    public int Gets;
    public TimeSpan Delay = TimeSpan.Zero;

    public async Task<LinkMapping?> GetAsync(string code, bool consistentRead, CancellationToken ct)
    {
        Interlocked.Increment(ref Gets);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        if (Fail) throw new DataStoreUnavailableException("down");
        return Items.TryGetValue(code, out var m) ? m : null;
    }

    public Task<ReserveOutcome> TryReserveAsync(LinkMapping mapping, CancellationToken ct)
    {
        if (Fail) throw new DataStoreUnavailableException("down");
        return Task.FromResult(Items.TryAdd(mapping.ShortCode, mapping) ? ReserveOutcome.Reserved : ReserveOutcome.CodeTaken);
    }

    public Task<LinkMapping?> TransitionAsync(string code, LinkStatus to, string? reason, long expectedVersion, DateTimeOffset now, bool clearLongUrl, CancellationToken ct)
    {
        lock (Items)
        {
            if (!Items.TryGetValue(code, out var m) || m.Version != expectedVersion) return Task.FromResult<LinkMapping?>(null);
            var updated = m with { Status = to, Version = m.Version + 1, UpdatedAt = now, StatusReason = reason, LongUrl = clearLongUrl ? null : m.LongUrl };
            Items[code] = updated;
            return Task.FromResult<LinkMapping?>(updated);
        }
    }
}

/// <summary>Same version-fencing semantics as the Redis Lua script.</summary>
public sealed class FakeCache : ILinkCache
{
    public readonly ConcurrentDictionary<string, CachedLink> Entries = new(StringComparer.Ordinal);
    public bool Fail;

    public ValueTask<CachedLink?> GetAsync(string code)
    {
        if (Fail) throw new CacheUnavailableException("down");
        return ValueTask.FromResult(Entries.TryGetValue(code, out var e) ? e : null);
    }

    public ValueTask SetIfNotOlderAsync(CachedLink entry, TimeSpan ttl)
    {
        if (Fail) throw new CacheUnavailableException("down");
        lock (Entries)
        {
            if (!Entries.TryGetValue(entry.Code, out var cur) || cur.Version <= entry.Version) Entries[entry.Code] = entry;
        }

        return ValueTask.CompletedTask;
    }
}

public sealed class FakeAllocator(params ulong[] ids) : IIdAllocator
{
    private readonly Queue<ulong> _fixed = new(ids);
    private ulong _next = 1000;
    public bool Fail;

    public ValueTask<ulong> NextAsync(CancellationToken ct)
    {
        if (Fail) throw new IdAllocationUnavailableException("down");
        lock (_fixed) return ValueTask.FromResult(_fixed.Count > 0 ? _fixed.Dequeue() : _next++);
    }
}

public sealed class FakeLease : IWriteLease
{
    public bool Held = true;
    public ValueTask<WriteLeaseState> GetAsync(CancellationToken ct) => ValueTask.FromResult(new WriteLeaseState(Held, Held ? "local-1" : "us-west-2", 1));
}

public sealed class FakeLimiter : IRateLimiter
{
    private readonly ConcurrentDictionary<string, int> _counts = new();
    public ValueTask<RateLimitDecision> AcquireAsync(string bucket, int limit, TimeSpan window, CancellationToken ct)
    {
        var n = _counts.AddOrUpdate(bucket, 1, (_, v) => v + 1);
        return ValueTask.FromResult(n <= limit
            ? new RateLimitDecision(true, limit, limit - n, null)
            : new RateLimitDecision(false, limit, 0, TimeSpan.FromSeconds(1800)));
    }
}

public sealed class FakeBlocklist(params string[] domains) : IBlockedDomainProvider
{
    public ValueTask<IReadOnlySet<string>> GetAsync(CancellationToken ct) => ValueTask.FromResult<IReadOnlySet<string>>(new HashSet<string>(domains));
}

public sealed class RecordingInvalidations : IInvalidationPublisher
{
    public readonly ConcurrentQueue<LinkInvalidation> Published = new();
    public Task PublishAsync(LinkInvalidation invalidation) { Published.Enqueue(invalidation); return Task.CompletedTask; }
}

public sealed class RecordingPurger : IEdgeCachePurger
{
    public readonly ConcurrentQueue<string> Purged = new();
    public void RequestPurge(string code) => Purged.Enqueue(code);
}

public sealed class NullIndex : ILinkIndex
{
    public Task RecordCreatedAsync(LinkMapping mapping, CancellationToken ct) => Task.CompletedTask;
    public Task RecordStatusAsync(string code, LinkStatus status, DateTimeOffset at, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<string>> FindArchiveCandidatesAsync(DateTimeOffset inactiveBefore, int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
}

public sealed class RecordingArchive : ILinkArchive
{
    public readonly List<LinkMapping> Stored = [];
    public Task StoreAsync(LinkMapping mapping, DateTimeOffset archivedAt, CancellationToken ct) { Stored.Add(mapping); return Task.CompletedTask; }
}

public sealed class DedupingSink : IClickSink
{
    public readonly Dictionary<string, EnrichedClick> Rows = new();
    public Task<SinkResult> StoreAsync(IReadOnlyList<EnrichedClick> batch, CancellationToken ct)
    {
        var inserted = batch.Count(c => Rows.TryAdd(c.EventId, c));
        return Task.FromResult(new SinkResult(inserted, batch.Count - inserted));
    }
}

public sealed class NoCountries : ICountryResolver
{
    public string? Resolve(string? ipPrefix) => ipPrefix?.StartsWith("203.0.113.", StringComparison.Ordinal) == true ? "AU" : null;
}

/// <summary>Wires the application layer against fakes with a controllable clock.</summary>
public sealed class Harness
{
    public readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
    public readonly InMemoryLinkStore Store = new();
    public readonly FakeCache Cache = new();
    public readonly FakeLease Lease = new();
    public readonly RecordingInvalidations Invalidations = new();
    public readonly RecordingPurger Purger = new();
    public readonly RecordingArchive Archive = new();
    public readonly CodePermutation Permutation = new(42);
    public FakeAllocator Allocator = new();
    public LinkOptions Links = new() { PublicBaseUrl = "https://sho.rt" };
    public CacheOptions CacheOpts = new() { HotKeyThreshold = 1, TtlJitterRatio = 0 };
    public QuotaOptions Quotas = new();
    public AnalyticsOptions Analytics = new();
    public readonly AppMetrics Metrics = new(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());

    public CacheTtlPolicy Ttl => new(Options.Create(CacheOpts));

    public CreateLinkHandler CreateHandler(IRateLimiter? limiter = null, params string[] blocked) => new(
        Store, Allocator, Permutation, Lease, limiter ?? new FakeLimiter(),
        new DestinationPolicy(new FakeBlocklist(blocked), Options.Create(Links), Metrics),
        Cache, Invalidations, new NullIndex(), Ttl, Options.Create(Links), Options.Create(Quotas),
        Options.Create(new RegionOptions()), Time, Metrics, NullLogger<CreateLinkHandler>.Instance);

    public LinkLifecycleService Lifecycle() => new(Store, Lease, Cache, Invalidations, Purger, new NullIndex(), Archive, Ttl, Time, Metrics,
        Options.Create(CacheOpts), NullLogger<LinkLifecycleService>.Instance);

    public HotKeyCache NewLocal() => new(Options.Create(CacheOpts), Time, Metrics);

    public LinkResolver Resolver(HotKeyCache? local = null) => new(local ?? NewLocal(), Cache, Store, Ttl, Options.Create(CacheOpts), Time, Metrics,
        NullLogger<LinkResolver>.Instance);

    public LinkMapping Seed(string code, string url = "https://example.com/", TimeSpan? expiresIn = null, string? user = "user_alice")
    {
        var m = LinkMapping.NewActive(code, url, Time.GetUtcNow(), expiresIn is { } e ? Time.GetUtcNow() + e : null, user, false, "local-1");
        Store.Items[code] = m;
        return m;
    }
}
