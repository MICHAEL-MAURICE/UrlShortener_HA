using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using UrlShortener.Api.Host;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Links;
using UrlShortener.Application.Redirects;
using UrlShortener.Domain.Codes;
using UrlShortener.Redirect.Host;

namespace UrlShortener.IntegrationTests;

/// <summary>API host + redirect host sharing Redis (same prefix, so L1 invalidations flow over pub/sub).</summary>
public sealed class StackFixture : IAsyncLifetime
{
    public string Prefix { get; } = $"it{Guid.NewGuid():N}"[..10] + ":";
    public HostFactory<CallerResolver> Api { get; private set; } = null!;
    public HostFactory<EdgeTrust> Redirect { get; private set; } = null!;
    public ApiClient Client { get; private set; } = null!;
    public HttpClient RedirectHttp { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await TestEnv.EnsureInfrastructureAsync();
        Api = new HostFactory<CallerResolver>(TestEnv.Settings(Prefix));
        Redirect = new HostFactory<EdgeTrust>(TestEnv.Settings(Prefix));
        Client = new ApiClient(Api.CreateClient());
        RedirectHttp = Redirect.CreateClient(new() { AllowAutoRedirect = false });
        // Make sure the redirect host's hosted services (pub/sub subscriber) are running.
        Assert.Equal(HttpStatusCode.OK, (await RedirectHttp.GetAsync("/healthz/live")).StatusCode);
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        await Api.DisposeAsync();
        await Redirect.DisposeAsync();
    }

    public async Task<string?> RedisValue(string code) =>
        (await Api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase().StringGetAsync(Prefix + "l:" + code)).ToString();
}

public class StackTests(StackFixture f) : IClassFixture<StackFixture>
{
    [Fact]
    public async Task Concurrent_creation_of_one_alias_has_exactly_one_winner()
    {
        var alias = TestEnv.Unique("race-");
        var responses = await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            f.Client.ShortenAsync(new { long_url = $"https://example.com/{i}", custom_alias = alias }, "dev-key-alice")));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(39, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        var conflict = await ApiClient.Json(responses.First(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal("alias_conflict", conflict.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Duplicate_destinations_get_distinct_codes_that_both_redirect()
    {
        const string url = "https://example.com/duplicate-destination";
        var a = await f.Client.CreateAsync(url);
        var b = await f.Client.CreateAsync(url);
        Assert.NotEqual(a, b);
        Assert.Equal(7, a.Length);
        foreach (var code in new[] { a, b })
        {
            var r = await f.RedirectHttp.GetAsync("/" + code);
            Assert.Equal(HttpStatusCode.Found, r.StatusCode);
            Assert.Equal(url, r.Headers.Location!.OriginalString);
        }
    }

    [Fact]
    public async Task Create_response_contract()
    {
        var r = await f.Client.ShortenAsync(new { long_url = "https://example.com/contract", expires_in_seconds = 3600 });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await ApiClient.Json(r);
        var code = j.GetProperty("short_code").GetString()!;
        Assert.Equal($"https://sho.rt/{code}", j.GetProperty("short_url").GetString());
        Assert.Equal($"https://sho.rt/{code}", r.Headers.Location!.OriginalString);
        Assert.Equal("https://example.com/contract", j.GetProperty("long_url").GetString());
        Assert.EndsWith("Z", j.GetProperty("created_at").GetString());
        var created = j.GetProperty("created_at").GetDateTimeOffset();
        Assert.Equal(created.AddHours(1), j.GetProperty("expires_at").GetDateTimeOffset());
    }

    [Fact]
    public async Task Redirect_is_302_with_independent_browser_and_edge_cache_policies()
    {
        var code = await f.Client.CreateAsync("https://example.com/302", expiresIn: 30);

        var direct = await f.RedirectHttp.GetAsync("/" + code);
        Assert.Equal(HttpStatusCode.Found, direct.StatusCode);
        Assert.Equal("https://example.com/302", direct.Headers.Location!.OriginalString);
        Assert.True(direct.Headers.CacheControl!.Private && direct.Headers.CacheControl.NoStore);

        using var viaEdge = new HttpRequestMessage(HttpMethod.Get, "/" + code);
        viaEdge.Headers.Add("X-Edge-Auth", TestEnv.EdgeSecret);
        var edge = await f.RedirectHttp.SendAsync(viaEdge);
        Assert.Equal(HttpStatusCode.Found, edge.StatusCode);
        var cc = edge.Headers.CacheControl!;
        Assert.True(cc.Public);
        Assert.Equal(TimeSpan.Zero, cc.MaxAge);
        Assert.InRange(cc.SharedMaxAge!.Value.TotalSeconds, 25, 30); // capped by the 30 s remaining lifetime, not EdgeMaxTtl (60 s)

        using var forged = new HttpRequestMessage(HttpMethod.Get, "/" + code);
        forged.Headers.Add("X-Edge-Auth", "wrong");
        var forgedCc = (await f.RedirectHttp.SendAsync(forged)).Headers.CacheControl!;
        Assert.True(forgedCc.Private && forgedCc.NoStore && forgedCc.SharedMaxAge is null);
    }

    [Fact]
    public async Task Unknown_and_malformed_codes_are_404_problem_details()
    {
        foreach (var path in new[] { "/nOtThErE", "/bad.code", "/" })
        {
            var r = await f.RedirectHttp.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Equal("not_found", (await ApiClient.Json(r)).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Disabled_link_stops_redirecting_across_L1_and_redis_immediately()
    {
        var code = await f.Client.CreateAsync("https://example.com/to-disable");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Found, (await f.RedirectHttp.GetAsync("/" + code)).StatusCode);
        }

        Assert.StartsWith("1|A|", await f.RedisValue(code));
        Assert.True(f.Redirect.Services.GetRequiredService<HotKeyCache>().TryGet(code, out _), "expected the key in L1");

        var disable = await f.Client.SendJson(HttpMethod.Post, $"/api/v1/links/{code}/disable", new { reason = "test" }, "dev-key-alice");
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.Equal("disabled", (await ApiClient.Json(disable)).GetProperty("status").GetString());
        Assert.StartsWith("2|I|", await f.RedisValue(code)); // version-fenced tombstone

        var deadline = DateTime.UtcNow.AddSeconds(2);
        HttpStatusCode status;
        do
        {
            status = (await f.RedirectHttp.GetAsync("/" + code)).StatusCode;
        } while (status != HttpStatusCode.NotFound && DateTime.UtcNow < deadline);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Expired_link_stops_redirecting_on_cached_paths()
    {
        var code = await f.Client.CreateAsync("https://example.com/expiring", expiresIn: 2);
        Assert.Equal(HttpStatusCode.Found, (await f.RedirectHttp.GetAsync("/" + code)).StatusCode);
        Assert.Equal(HttpStatusCode.Found, (await f.RedirectHttp.GetAsync("/" + code)).StatusCode);
        await Task.Delay(2300);
        Assert.Equal(HttpStatusCode.NotFound, (await f.RedirectHttp.GetAsync("/" + code)).StatusCode);
    }

    [Fact]
    public async Task Stale_cache_fill_cannot_resurrect_a_disabled_link_in_redis()
    {
        var cache = f.Redirect.Services.GetRequiredService<ILinkCache>();
        var code = TestEnv.Unique("fill");
        await cache.SetIfNotOlderAsync(new CachedLink(code, 2, CachedState.Inactive, null, null), TimeSpan.FromMinutes(1));
        await cache.SetIfNotOlderAsync(new CachedLink(code, 1, CachedState.Active, "https://stale.example/", null), TimeSpan.FromMinutes(1));
        Assert.Equal(CachedState.Inactive, (await cache.GetAsync(code))!.State);
    }

    [Fact]
    public async Task New_alias_is_served_immediately_after_a_cached_miss()
    {
        var alias = TestEnv.Unique("late-");
        Assert.Equal(HttpStatusCode.NotFound, (await f.RedirectHttp.GetAsync("/" + alias)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.RedirectHttp.GetAsync("/" + alias)).StatusCode); // now negatively cached (Redis + L1)
        Assert.StartsWith("0|M|", await f.RedisValue(alias));
        await f.Client.CreateAsync("https://example.com/late", alias: alias);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        HttpStatusCode status;
        do
        {
            status = (await f.RedirectHttp.GetAsync("/" + alias)).StatusCode;
        } while (status != HttpStatusCode.Found && DateTime.UtcNow < deadline);
        Assert.Equal(HttpStatusCode.Found, status);
    }

    [Fact]
    public async Task Stats_are_owner_only_and_anonymous_links_are_admin_only()
    {
        var code = await f.Client.CreateAsync("https://example.com/owned", "dev-key-alice");
        var path = $"/api/v1/stats/{code}";
        Assert.Equal(HttpStatusCode.OK, (await f.Client.SendJson(HttpMethod.Get, path, null, "dev-key-alice")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.SendJson(HttpMethod.Get, path, null, "dev-key-bob")).StatusCode);
        var anon = await f.Client.SendJson(HttpMethod.Get, path, null);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        Assert.NotEmpty(anon.Headers.WwwAuthenticate);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.SendJson(HttpMethod.Get, path, null, "dev-key-admin")).StatusCode);

        var anonymousLink = await f.Client.CreateAsync("https://example.com/anon", apiKey: null);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.SendJson(HttpMethod.Get, $"/api/v1/stats/{anonymousLink}", null, "dev-key-alice")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.SendJson(HttpMethod.Get, $"/api/v1/stats/{anonymousLink}", null, "dev-key-admin")).StatusCode);
    }

    [Theory]
    [InlineData("{not json", "malformed_request", 400)]
    [InlineData("""{"long_url":"ftp://example.com"}""", "invalid_url", 400)]
    [InlineData("""{"long_url":"https://example.com","custom_alias":"API"}""", "invalid_alias", 400)]
    [InlineData("""{"long_url":"https://example.com","expires_in_seconds":-5}""", "invalid_expiry", 400)]
    [InlineData("""{"long_url":"https://x.malware.test/"}""", "destination_blocked", 403)]
    [InlineData("""{"long_url":"http://169.254.169.254/"}""", "destination_blocked", 403)]
    public async Task Errors_use_one_problem_details_contract(string body, string code, int status)
    {
        var r = await f.Client.ShortenAsync(body);
        Assert.Equal(status, (int)r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType!.MediaType);
        var j = await ApiClient.Json(r);
        Assert.Equal(code, j.GetProperty("code").GetString());
        Assert.True(j.TryGetProperty("trace_id", out _));
    }

    [Fact]
    public async Task Invalid_api_key_is_401_not_silent_anonymous()
    {
        var r = await f.Client.ShortenAsync(new { long_url = "https://example.com" }, "not-a-real-key");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task Abuse_report_then_admin_disable_workflow()
    {
        var code = await f.Client.CreateAsync("https://example.com/phish", apiKey: null);
        var report = await f.Client.SendJson(HttpMethod.Post, $"/api/v1/links/{code}/report", new { reason = "phishing", details = "fake login page" });
        Assert.Equal(HttpStatusCode.Accepted, report.StatusCode);
        var queue = await f.Client.SendJson(HttpMethod.Get, "/api/v1/admin/abuse-reports", null, "dev-key-admin");
        Assert.Contains((await ApiClient.Json(queue)).EnumerateArray(), e => e.GetProperty("short_code").GetString() == code);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.SendJson(HttpMethod.Get, "/api/v1/admin/abuse-reports", null, "dev-key-bob")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.SendJson(HttpMethod.Post, $"/api/v1/links/{code}/disable", new { }, "dev-key-alice")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.SendJson(HttpMethod.Post, $"/api/v1/links/{code}/disable", new { reason = "phishing" }, "dev-key-admin")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.RedirectHttp.GetAsync("/" + code)).StatusCode);
        var after = await ApiClient.Json(await f.Client.SendJson(HttpMethod.Get, "/api/v1/admin/abuse-reports", null, "dev-key-admin"));
        Assert.DoesNotContain(after.EnumerateArray(), e => e.GetProperty("short_code").GetString() == code);
    }

    [Fact]
    public async Task Soft_delete_and_archival_keep_code_ownership()
    {
        var alias = TestEnv.Unique("keep-");
        await f.Client.CreateAsync("https://example.com/keep", alias: alias);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.SendJson(HttpMethod.Delete, $"/api/v1/links/{alias}", null, "dev-key-alice")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.RedirectHttp.GetAsync("/" + alias)).StatusCode);

        var lifecycle = f.Api.Services.GetRequiredService<LinkLifecycleService>();
        Assert.True(await lifecycle.ArchiveAsync(alias, default));
        var link = await ApiClient.Json(await f.Client.SendJson(HttpMethod.Get, $"/api/v1/links/{alias}", null, "dev-key-alice"));
        Assert.Equal("archived", link.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, link.GetProperty("long_url").ValueKind);

        var reuse = await f.Client.ShortenAsync(new { long_url = "https://attacker.example/", custom_alias = alias }, "dev-key-bob");
        Assert.Equal(HttpStatusCode.Conflict, reuse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.SendJson(HttpMethod.Get, $"/api/v1/stats/{alias}", null, "dev-key-alice")).StatusCode);
    }

    [Fact]
    public async Task Generated_code_already_owned_by_an_alias_advances_to_the_next_id()
    {
        // Deterministic allocator in an unused region slot so the next generated codes are predictable.
        var start = IdSpace.SlotStart(7) + (ulong)Random.Shared.NextInt64(1, 1_000_000_000);
        var allocator = new SequenceAllocator(start);
        await using var api = new HostFactory<CallerResolver>(TestEnv.Settings(f.Prefix), s => s.AddSingleton<IIdAllocator>(allocator));
        var client = new ApiClient(api.CreateClient());
        var permutation = api.Services.GetRequiredService<CodePermutation>();
        var squatted = permutation.ToCode(start);

        await client.CreateAsync("https://alias-owner.example/", alias: squatted); // alias takes the next generated code
        var generated = await client.CreateAsync("https://generated.example/");

        Assert.Equal(permutation.ToCode(start + 1), generated);
        var owner = await ApiClient.Json(await client.SendJson(HttpMethod.Get, $"/api/v1/links/{squatted}", null, "dev-key-alice"));
        Assert.Equal("https://alias-owner.example/", owner.GetProperty("long_url").GetString());
        Assert.True(owner.GetProperty("is_custom").GetBoolean());
    }

    private sealed class SequenceAllocator(ulong start) : IIdAllocator
    {
        private long _next = (long)start;
        public ValueTask<ulong> NextAsync(CancellationToken ct) => ValueTask.FromResult((ulong)(Interlocked.Increment(ref _next) - 1));
    }
}

public class IdempotentReservationTests
{
    [Fact]
    public async Task Retried_conditional_put_of_the_same_mapping_succeeds_but_a_different_one_conflicts()
    {
        await TestEnv.EnsureInfrastructureAsync();
        var settings = TestEnv.Settings($"ir{Guid.NewGuid():N}"[..10] + ":");
        await using var api = new HostFactory<CallerResolver>(settings);
        var store = api.Services.GetRequiredService<ILinkStore>();
        var now = DateTimeOffset.UtcNow;
        now = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        var mapping = UrlShortener.Domain.Links.LinkMapping.NewActive(TestEnv.Unique("idem-"), "https://e.example/x", now, now.AddDays(1), "user_alice", true, "local-1");
        Assert.Equal(ReserveOutcome.Reserved, await store.TryReserveAsync(mapping, default));
        Assert.Equal(ReserveOutcome.Reserved, await store.TryReserveAsync(mapping, default));           // SDK retry after a lost response
        Assert.Equal(ReserveOutcome.CodeTaken, await store.TryReserveAsync(mapping with { UserId = "user_bob" }, default));
    }
}
