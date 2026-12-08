using UrlShortener.Application.Common;
using UrlShortener.Application.Links;
using UrlShortener.Domain.Accounts;
using UrlShortener.Domain.Codes;

namespace UrlShortener.UnitTests;

public class CreateLinkTests
{
    private static readonly Caller Alice = new("user_alice", PlanTier.Registered, false, "198.51.100.7");

    [Fact]
    public async Task Duplicate_destinations_get_distinct_codes()
    {
        var h = new Harness();
        var handler = h.CreateHandler();
        var a = await handler.HandleAsync(new("https://example.com/same", null, null, null), Alice, default);
        var b = await handler.HandleAsync(new("https://example.com/same", null, null, null), Alice, default);
        Assert.True(a.IsSuccess && b.IsSuccess);
        Assert.NotEqual(a.Value!.ShortCode, b.Value!.ShortCode);
        Assert.All(new[] { a.Value, b.Value }, m => Assert.Equal(IdSpace.CodeLength, m.ShortCode.Length));
    }

    [Fact]
    public async Task Concurrent_requests_for_one_alias_produce_exactly_one_winner()
    {
        var h = new Harness { Quotas = new QuotaOptions { RegisteredPerHour = 1000 } };
        var handler = h.CreateHandler();
        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ =>
            Task.Run(() => handler.HandleAsync(new("https://example.com/x", "launch-day", null, null), Alice, default))));
        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Equal("alias_conflict", r.Error!.Code));
    }

    [Fact]
    public async Task Generated_code_already_taken_by_an_alias_advances_and_retries()
    {
        var h = new Harness();
        h.Allocator = new FakeAllocator(10, 11);
        var handler = h.CreateHandler();
        var squatted = h.Permutation.ToCode(10);
        var alias = await handler.HandleAsync(new("https://alias.example/", squatted, null, null), Alice, default);
        Assert.True(alias.IsSuccess);

        var generated = await handler.HandleAsync(new("https://gen.example/", null, null, null), Alice, default);
        Assert.True(generated.IsSuccess);
        Assert.Equal(h.Permutation.ToCode(11), generated.Value!.ShortCode);
        Assert.Equal("https://alias.example/", h.Store.Items[squatted].LongUrl); // alias untouched
    }

    [Fact]
    public async Task Collision_retries_are_bounded()
    {
        var h = new Harness { Links = new LinkOptions { MaxGeneratedCodeAttempts = 3 } };
        h.Allocator = new FakeAllocator(1, 2, 3);
        foreach (var id in new ulong[] { 1, 2, 3 })
        {
            h.Seed(h.Permutation.ToCode(id));
        }

        var r = await h.CreateHandler().HandleAsync(new("https://e.example/", null, null, null), Alice, default);
        Assert.Equal("code_generation_exhausted", r.Error!.Code);
        Assert.Equal(ErrorKind.Unavailable, r.Error.Kind);
    }

    [Fact]
    public async Task Quota_exceeded_returns_429_with_retry_after()
    {
        var h = new Harness { Quotas = new QuotaOptions { AnonymousPerHour = 2 } };
        var handler = h.CreateHandler();
        var anon = Caller.Anonymous("203.0.113.9");
        for (var i = 0; i < 2; i++) Assert.True((await handler.HandleAsync(new("https://e.example/", null, null, null), anon, default)).IsSuccess);
        var third = await handler.HandleAsync(new("https://e.example/", null, null, null), anon, default);
        Assert.Equal(ErrorKind.QuotaExceeded, third.Error!.Kind);
        Assert.NotNull(third.Error.RetryAfter);
    }

    [Fact]
    public async Task Per_user_override_beats_plan_quota()
    {
        var h = new Harness { Quotas = new QuotaOptions { RegisteredPerHour = 1 } };
        var handler = h.CreateHandler();
        var vip = Alice with { QuotaOverridePerHour = 5 };
        for (var i = 0; i < 5; i++) Assert.True((await handler.HandleAsync(new("https://e.example/", null, null, null), vip, default)).IsSuccess);
    }

    [Theory]
    [InlineData("https://evil.malware.test/payload", "destination_blocked")]
    [InlineData("http://192.168.1.1/", "destination_blocked")]
    [InlineData("not a url", "invalid_url")]
    public async Task Rejects_bad_destinations(string url, string code)
    {
        var r = await new Harness().CreateHandler(null, "malware.test").HandleAsync(new(url, null, null, null), Alice, default);
        Assert.Equal(code, r.Error!.Code);
    }

    [Fact]
    public async Task Default_expiry_and_explicit_expiry_are_utc_and_bounded()
    {
        var h = new Harness();
        var handler = h.CreateHandler();
        var d = await handler.HandleAsync(new("https://e.example/", null, null, null), Alice, default);
        Assert.Equal(h.Time.GetUtcNow() + h.Links.DefaultExpiry, d.Value!.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, d.Value.CreatedAt.Offset);

        var tooSoon = await handler.HandleAsync(new("https://e.example/", null, null, 5), Alice, default);
        Assert.Equal("invalid_expiry", tooSoon.Error!.Code);
        var both = await handler.HandleAsync(new("https://e.example/", null, h.Time.GetUtcNow().AddDays(1), 3600), Alice, default);
        Assert.Equal("invalid_expiry", both.Error!.Code);
        var past = await handler.HandleAsync(new("https://e.example/", null, h.Time.GetUtcNow().AddDays(-1), null), Alice, default);
        Assert.Equal("invalid_expiry", past.Error!.Code);
    }

    [Fact]
    public async Task Creation_is_refused_when_this_region_does_not_hold_the_write_lease()
    {
        var h = new Harness();
        h.Lease.Held = false;
        var r = await h.CreateHandler().HandleAsync(new("https://e.example/", null, null, null), Alice, default);
        Assert.Equal("not_write_region", r.Error!.Code);
        Assert.Empty(h.Store.Items);
    }

    [Fact]
    public async Task Id_allocation_failure_is_503_not_500()
    {
        var h = new Harness();
        h.Allocator.Fail = true;
        var r = await h.CreateHandler().HandleAsync(new("https://e.example/", null, null, null), Alice, default);
        Assert.Equal("id_allocation_unavailable", r.Error!.Code);
    }

    [Fact]
    public async Task Creating_an_alias_overwrites_a_cached_negative_entry_and_notifies_L1()
    {
        var h = new Harness();
        h.Cache.Entries["fresh-alias"] = UrlShortener.Application.Redirects.CachedLink.Missing("fresh-alias");
        var r = await h.CreateHandler().HandleAsync(new("https://e.example/", "fresh-alias", null, null), Alice, default);
        Assert.True(r.IsSuccess);
        Assert.Equal(UrlShortener.Application.Redirects.CachedState.Active, h.Cache.Entries["fresh-alias"].State);
        Assert.Contains(h.Invalidations.Published, i => i.Code == "fresh-alias");
    }
}
