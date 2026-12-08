using UrlShortener.Application.Redirects;
using UrlShortener.Domain.Accounts;
using UrlShortener.Domain.Links;

namespace UrlShortener.UnitTests;

public class ResolverTests
{
    [Fact]
    public async Task Active_link_redirects_and_fills_redis()
    {
        var h = new Harness();
        h.Seed("abc1234", "https://example.com/target");
        var r = await h.Resolver().ResolveAsync("abc1234");
        Assert.Equal(ResolutionKind.Redirect, r.Kind);
        Assert.Equal("https://example.com/target", r.LongUrl);
        Assert.Equal(ResolutionLayer.Store, r.Layer);
        Assert.Equal(CachedState.Active, h.Cache.Entries["abc1234"].State);
    }

    [Fact]
    public async Task Case_is_preserved_end_to_end()
    {
        var h = new Harness();
        h.Seed("AbC1234", "https://upper.example/");
        h.Seed("abc1234", "https://lower.example/");
        var resolver = h.Resolver();
        Assert.Equal("https://upper.example/", (await resolver.ResolveAsync("AbC1234")).LongUrl);
        Assert.Equal("https://lower.example/", (await resolver.ResolveAsync("abc1234")).LongUrl);
        Assert.Equal(ResolutionKind.NotFound, (await resolver.ResolveAsync("ABC1234")).Kind);
    }

    [Fact]
    public async Task Expiry_is_enforced_on_the_redis_path()
    {
        var h = new Harness();
        // A cached Active entry whose link has expired (e.g. an entry written with a long TTL by an older build).
        h.Cache.Entries["exp0001"] = new CachedLink("exp0001", 1, CachedState.Active, "https://e.example/", h.Time.GetUtcNow().AddSeconds(-1));
        var r = await h.Resolver().ResolveAsync("exp0001");
        Assert.Equal(ResolutionKind.NotFound, r.Kind);
        Assert.Equal(ResolutionLayer.Redis, r.Layer);
        Assert.Equal("expired", r.Reason);
        Assert.Equal(0, h.Store.Gets);
    }

    [Fact]
    public async Task Expiry_is_enforced_on_the_in_process_path()
    {
        var h = new Harness { CacheOpts = { LocalTtl = TimeSpan.FromMinutes(5) } };
        h.Seed("exp0002", expiresIn: TimeSpan.FromSeconds(3));
        var local = h.NewLocal();
        var resolver = h.Resolver(local);
        Assert.Equal(ResolutionKind.Redirect, (await resolver.ResolveAsync("exp0002")).Kind);
        Assert.Equal(ResolutionLayer.Local, (await resolver.ResolveAsync("exp0002")).Layer);
        h.Time.Advance(TimeSpan.FromSeconds(2.5));
        Assert.Equal(ResolutionKind.Redirect, (await resolver.ResolveAsync("exp0002")).Kind);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        var r = await resolver.ResolveAsync("exp0002");
        Assert.Equal(ResolutionKind.NotFound, r.Kind); // L1 TTL was capped by the remaining lifetime
    }

    [Fact]
    public async Task Disable_is_visible_immediately_across_L1_and_redis()
    {
        var h = new Harness();
        h.Seed("dis0001", user: "user_alice");
        var local = h.NewLocal();
        var resolver = h.Resolver(local);
        await resolver.ResolveAsync("dis0001");
        Assert.Equal(ResolutionLayer.Local, (await resolver.ResolveAsync("dis0001")).Layer);

        var result = await h.Lifecycle().DisableAsync("dis0001", new Caller("user_alice", PlanTier.Registered, false, "1.1.1.1"), "test", default);
        Assert.True(result.IsSuccess);
        foreach (var inv in h.Invalidations.Published) local.Apply(inv); // what the pub/sub subscriber does

        var after = await resolver.ResolveAsync("dis0001");
        Assert.Equal(ResolutionKind.NotFound, after.Kind);
        Assert.Equal("inactive", after.Reason);
        Assert.Equal(CachedState.Inactive, h.Cache.Entries["dis0001"].State);
        Assert.Contains("dis0001", h.Purger.Purged);
    }

    [Fact]
    public async Task A_stale_fill_cannot_overwrite_a_disable_tombstone()
    {
        var h = new Harness();
        var local = h.NewLocal();
        var stale = new CachedLink("race001", 1, CachedState.Active, "https://e.example/", null);
        local.Apply(new UrlShortener.Application.Abstractions.LinkInvalidation("race001", 2, CachedState.Inactive));
        local.Admit(stale, TimeSpan.FromSeconds(5));
        Assert.True(local.TryGet("race001", out var e));
        Assert.Equal(CachedState.Inactive, e.State);

        await h.Cache.SetIfNotOlderAsync(new CachedLink("race001", 2, CachedState.Inactive, null, null), TimeSpan.FromHours(1));
        await h.Cache.SetIfNotOlderAsync(stale, TimeSpan.FromHours(1));
        Assert.Equal(CachedState.Inactive, h.Cache.Entries["race001"].State);
    }

    [Fact]
    public async Task Authoritative_miss_is_404_and_negatively_cached()
    {
        var h = new Harness();
        var r = await h.Resolver().ResolveAsync("nope123");
        Assert.Equal(ResolutionKind.NotFound, r.Kind);
        Assert.Equal(CachedState.Missing, h.Cache.Entries["nope123"].State);
        Assert.Equal(2, h.Store.Gets); // eventually consistent read + consistent re-read before declaring a miss
    }

    [Fact]
    public async Task Redis_outage_falls_back_to_the_store()
    {
        var h = new Harness();
        h.Seed("red0001");
        h.Cache.Fail = true;
        var r = await h.Resolver().ResolveAsync("red0001");
        Assert.Equal(ResolutionKind.Redirect, r.Kind);
        Assert.Equal(ResolutionLayer.Store, r.Layer);
    }

    [Fact]
    public async Task Store_outage_is_503_never_404()
    {
        var h = new Harness();
        h.Cache.Fail = true;
        h.Store.Fail = true;
        var r = await h.Resolver().ResolveAsync("any0001");
        Assert.Equal(ResolutionKind.Unavailable, r.Kind);
    }

    [Fact]
    public async Task Cold_viral_key_is_coalesced_into_one_store_read()
    {
        var h = new Harness();
        h.Seed("viral01");
        h.Store.Delay = TimeSpan.FromMilliseconds(50);
        h.Cache.Fail = true; // worst case: Redis down, every request would hit the store
        var resolver = h.Resolver();
        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => resolver.ResolveAsync("viral01").AsTask()));
        Assert.All(results, r => Assert.Equal(ResolutionKind.Redirect, r.Kind));
        Assert.True(h.Store.Gets <= 2, $"store reads: {h.Store.Gets}");
    }

    [Fact]
    public async Task Store_backpressure_sheds_load_with_503()
    {
        var h = new Harness { CacheOpts = { DataStoreMaxConcurrency = 1, DataStoreQueueTimeout = TimeSpan.FromMilliseconds(1), LocalEnabled = false } };
        for (var i = 0; i < 20; i++) h.Seed($"bp{i:00000}");
        h.Store.Delay = TimeSpan.FromMilliseconds(100);
        h.Cache.Fail = true;
        var resolver = h.Resolver();
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => resolver.ResolveAsync($"bp{i:00000}").AsTask()));
        Assert.Contains(results, r => r.Kind == ResolutionKind.Unavailable && r.Reason == "store_backpressure");
        Assert.DoesNotContain(results, r => r.Kind == ResolutionKind.NotFound);
    }

    [Fact]
    public async Task Malformed_codes_are_rejected_without_io()
    {
        var h = new Harness();
        var r = await h.Resolver().ResolveAsync("bad.code");
        Assert.Equal(ResolutionKind.NotFound, r.Kind);
        Assert.Equal(0, h.Store.Gets);
    }

    [Fact]
    public async Task Hot_key_admission_requires_threshold()
    {
        var h = new Harness { CacheOpts = { HotKeyThreshold = 3 } };
        h.Seed("hot0001");
        var local = h.NewLocal();
        var resolver = h.Resolver(local);
        await resolver.ResolveAsync("hot0001");
        await resolver.ResolveAsync("hot0001");
        Assert.False(local.TryGet("hot0001", out _));
        await resolver.ResolveAsync("hot0001");
        Assert.True(local.TryGet("hot0001", out _));
    }
}

public class CacheTtlPolicyTests
{
    [Fact]
    public void Positive_ttls_and_edge_ttl_are_capped_by_remaining_lifetime()
    {
        var h = new Harness();
        var now = h.Time.GetUtcNow();
        var entry = new CachedLink("x", 1, CachedState.Active, "https://e/", now.AddSeconds(20));
        Assert.Equal(TimeSpan.FromSeconds(20), h.Ttl.ForRedis(entry, now));
        Assert.Equal(TimeSpan.FromSeconds(5), h.Ttl.ForLocal(entry, now));
        Assert.Equal(TimeSpan.FromSeconds(20), h.Ttl.ForEdge(entry.ExpiresAt, now));
        Assert.Equal(TimeSpan.FromSeconds(60), h.Ttl.ForEdge(null, now));
        Assert.Equal(TimeSpan.Zero, h.Ttl.ForEdge(now.AddMilliseconds(500), now));
    }

    [Fact]
    public void Jitter_stays_within_bounds()
    {
        var h = new Harness { CacheOpts = { TtlJitterRatio = 0.1 } };
        var entry = new CachedLink("x", 1, CachedState.Active, "https://e/", null);
        for (var i = 0; i < 200; i++)
        {
            var ttl = h.Ttl.ForRedis(entry, h.Time.GetUtcNow());
            Assert.InRange(ttl.TotalMinutes, 13.5, 16.5);
        }
    }
}
