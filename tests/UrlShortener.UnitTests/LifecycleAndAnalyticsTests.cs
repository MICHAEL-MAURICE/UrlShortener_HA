using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Accounts;
using UrlShortener.Domain.Analytics;
using UrlShortener.Domain.Links;
using UrlShortener.Infrastructure.Redis;

namespace UrlShortener.UnitTests;

public class LifecycleTests
{
    private static readonly Caller Alice = new("user_alice", PlanTier.Registered, false, "1.1.1.1");
    private static readonly Caller Bob = new("user_bob", PlanTier.Registered, false, "1.1.1.2");
    private static readonly Caller Admin = new("user_admin", PlanTier.Registered, true, "1.1.1.3");

    [Fact]
    public async Task Only_owner_or_admin_can_disable()
    {
        var h = new Harness();
        h.Seed("own0001", user: "user_alice");
        Assert.Equal(ErrorKind.Forbidden, (await h.Lifecycle().DisableAsync("own0001", Bob, null, default)).Error!.Kind);
        Assert.Equal(ErrorKind.Unauthenticated, (await h.Lifecycle().DisableAsync("own0001", Caller.Anonymous("9.9.9.9"), null, default)).Error!.Kind);
        Assert.True((await h.Lifecycle().DisableAsync("own0001", Admin, "phishing", default)).IsSuccess);
    }

    [Fact]
    public async Task Anonymous_links_are_manageable_only_by_admins()
    {
        var h = new Harness();
        h.Seed("anon001", user: null);
        Assert.Equal(ErrorKind.Forbidden, (await h.Lifecycle().GetAsync("anon001", Alice, default)).Error!.Kind);
        Assert.True((await h.Lifecycle().GetAsync("anon001", Admin, default)).IsSuccess);
    }

    [Fact]
    public async Task Disable_is_idempotent_and_terminal()
    {
        var h = new Harness();
        h.Seed("term001", user: "user_alice");
        var first = await h.Lifecycle().DisableAsync("term001", Alice, null, default);
        var second = await h.Lifecycle().DisableAsync("term001", Alice, null, default);
        Assert.Equal(first.Value!.Version, second.Value!.Version);
        Assert.Equal(LinkStatus.Disabled, h.Store.Items["term001"].Status);
        // the code stays owned: a new alias with the same name loses the conditional insert
        var r = await h.CreateHandler().HandleAsync(new("https://new.example/", "term001", null, null), Alice, default);
        Assert.Equal("alias_conflict", r.Error!.Code);
    }

    [Fact]
    public async Task Archival_keeps_a_tombstone_that_owns_the_code()
    {
        var h = new Harness();
        h.Seed("arch001", expiresIn: TimeSpan.FromDays(1));
        h.Time.Advance(TimeSpan.FromDays(2));
        Assert.True(await h.Lifecycle().ArchiveAsync("arch001", default));
        var item = h.Store.Items["arch001"];
        Assert.Equal(LinkStatus.Archived, item.Status);
        Assert.Null(item.LongUrl);
        Assert.Single(h.Archive.Stored);
        Assert.False((await h.CreateHandler().HandleAsync(new("https://x.example/", "arch001", null, null), Alice, default)).IsSuccess);
    }

    [Fact]
    public async Task Active_unexpired_links_are_not_archived()
    {
        var h = new Harness();
        h.Seed("live001", expiresIn: TimeSpan.FromDays(10));
        Assert.False(await h.Lifecycle().ArchiveAsync("live001", default));
    }
}

public class StatsAuthorizationTests
{
    private sealed class EmptyReader : UrlShortener.Application.Abstractions.IStatsReader
    {
        public Task<LinkStats> ReadAsync(string code, DateOnly from, DateOnly to, StatsGranularity g, int topN, CancellationToken ct) =>
            Task.FromResult(new LinkStats(code, from, to, g, 0, 0, [], [], [], [], null));
    }

    private static StatsQueryHandler Handler(Harness h) => new(h.Store, new EmptyReader(), Options.Create(h.Analytics), h.Time);

    [Fact]
    public async Task Stats_are_owner_only()
    {
        var h = new Harness();
        h.Seed("stat001", user: "user_alice");
        var q = new StatsQuery("stat001", null, null, StatsGranularity.Day);
        Assert.True((await Handler(h).HandleAsync(q, new("user_alice", PlanTier.Registered, false, "x"), default)).IsSuccess);
        Assert.Equal(ErrorKind.Forbidden, (await Handler(h).HandleAsync(q, new("user_bob", PlanTier.Registered, false, "x"), default)).Error!.Kind);
        Assert.Equal(ErrorKind.Unauthenticated, (await Handler(h).HandleAsync(q, Caller.Anonymous("x"), default)).Error!.Kind);
        Assert.True((await Handler(h).HandleAsync(q, new("user_admin", PlanTier.Registered, true, "x"), default)).IsSuccess);
    }

    [Fact]
    public async Task Stats_ranges_are_bounded()
    {
        var h = new Harness();
        h.Seed("stat002", user: "user_alice");
        var alice = new Caller("user_alice", PlanTier.Registered, false, "x");
        var today = DateOnly.FromDateTime(h.Time.GetUtcNow().UtcDateTime);
        Assert.Equal("invalid_range", (await Handler(h).HandleAsync(new("stat002", today.AddDays(-200), today, StatsGranularity.Day), alice, default)).Error!.Code);
        Assert.Equal("invalid_range", (await Handler(h).HandleAsync(new("stat002", today.AddDays(-10), today, StatsGranularity.Hour), alice, default)).Error!.Code);
        Assert.Equal("invalid_range", (await Handler(h).HandleAsync(new("stat002", today, today.AddDays(-1), StatsGranularity.Day), alice, default)).Error!.Code);
    }
}

public class AnalyticsTests
{
    [Fact]
    public void HyperLogLog_estimates_within_5_percent_and_merges_as_a_union()
    {
        var a = new HyperLogLog();
        var b = new HyperLogLog();
        var rng = new Random(7);
        var hashes = Enumerable.Range(0, 20_000).Select(_ => (ulong)rng.NextInt64() ^ ((ulong)rng.NextInt64() << 32)).ToArray();
        foreach (var x in hashes[..12_000]) a.Add(x);
        foreach (var x in hashes[8_000..]) b.Add(x); // 4,000 overlap
        Assert.InRange(a.Estimate(), 12_000 * 0.95, 12_000 * 1.05);
        a.Merge(b);
        Assert.InRange(a.Estimate(), 20_000 * 0.95, 20_000 * 1.05);
        Assert.InRange(HyperLogLog.FromBytes(a.ToBytes()).Estimate(), 19_000, 21_000);
    }

    [Theory]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) Mobile/15E148", "mobile")]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 17_0 like Mac OS X)", "tablet")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; SM-X200)", "tablet")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) Mobile Safari/537.36", "mobile")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/130.0", "desktop")]
    [InlineData("Googlebot/2.1 (+http://www.google.com/bot.html)", "bot")]
    [InlineData("curl/8.5.0", "bot")]
    [InlineData(null, "unknown")]
    public void Classifies_devices(string? ua, string expected) => Assert.Equal(expected, ClickEnricher.ClassifyDevice(ua));

    [Theory]
    [InlineData("https://www.Google.com/search?q=secret", "google.com")]
    [InlineData("android-app://com.slack", "com.slack")]
    [InlineData("", "(direct)")]
    [InlineData("not a url", "(invalid)")]
    public void Normalizes_referrers_to_a_domain(string referrer, string expected) => Assert.Equal(expected, ClickEnricher.NormalizeReferrer(referrer));

    [Fact]
    public async Task Replayed_and_duplicate_events_are_counted_once_and_late_events_dropped()
    {
        var h = new Harness();
        var sink = new DedupingSink();
        var processor = new ClickProcessor(sink, new ClickEnricher(new NoCountries()), Options.Create(h.Analytics), h.Time, h.Metrics, NullLogger<ClickProcessor>.Instance);
        var factory = new ClickEventFactory(Options.Create(h.Analytics), h.Time);
        var events = Enumerable.Range(0, 10).Select(i => factory.Create("abc1234", $"edge-{i}", "edge", "hit",
            System.Net.IPAddress.Parse($"203.0.113.{i}"), "curl/8", null, null, false)).ToList();
        var dupInBatch = events.Append(events[0]).ToList();

        var first = await processor.ProcessAsync(dupInBatch, default);
        var replay = await processor.ProcessAsync(events, default);
        Assert.Equal(10, first.Inserted);
        Assert.Equal(1, first.Duplicates);
        Assert.Equal(0, replay.Inserted);
        Assert.Equal(10, replay.Duplicates);
        Assert.All(sink.Rows.Values, r => Assert.Equal("AU", r.Country));

        var late = events[0] with { EventId = "late-1", OccurredAt = h.Time.GetUtcNow().AddDays(-40) };
        Assert.Equal(1, (await processor.ProcessAsync([late], default)).Late);
    }

    [Fact]
    public void Capture_truncates_ip_and_never_publishes_it_raw()
    {
        var h = new Harness();
        var e = new ClickEventFactory(Options.Create(h.Analytics), h.Time).Create("c", null, "origin", "origin",
            System.Net.IPAddress.Parse("198.51.100.77"), "ua", "https://r.example/", "de", degrade: false);
        Assert.Equal("198.51.100.0/24", e.IpPrefix);
        Assert.Equal("DE", e.Country);
        Assert.Equal(32, e.EventId.Length);
        Assert.Equal("2001:db8:1::/48", ClickEventFactory.TruncateIp(System.Net.IPAddress.Parse("2001:db8:1:2:3::4")));
    }

    [Fact]
    public void Degraded_capture_sheds_ua_and_referrer()
    {
        var h = new Harness();
        var e = new ClickEventFactory(Options.Create(h.Analytics), h.Time).Create("c", null, "origin", "origin", null, "ua", "https://r/", null, degrade: true);
        Assert.Null(e.UserAgent);
        Assert.Null(e.Referrer);
        Assert.True(e.Degraded);
    }
}

public class RedisCodecAndLimiterMathTests
{
    [Fact]
    public void Cache_entries_round_trip_including_pipes_in_urls()
    {
        var entry = new UrlShortener.Application.Redirects.CachedLink("Ab1", 7, UrlShortener.Application.Redirects.CachedState.Active,
            "https://e.example/a|b?c=d", DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000));
        Assert.Equal(entry, RedisLinkCache.Decode("Ab1", RedisLinkCache.Encode(entry)));
        Assert.Null(RedisLinkCache.Decode("x", "garbage"));
    }

    [Fact]
    public void Retry_after_waits_for_the_window_to_slide()
    {
        const long hour = 3_600_000;
        // Limit 10, 10 used in this window, nothing previous, 15 min elapsed → next window + 0
        Assert.Equal(TimeSpan.FromSeconds(2700 + 360), RedisRateLimiter.RetryAfter(10, 10, 0, hour, 900_000));
        // Limit 10, 0 in this window, 10 previous, 30 min elapsed: need prev weight ≤ 9/10 → ~already past? weight=0.5 → would be allowed;
        // with 20 previous: need 20*(1-t/W) ≤ 9 → t ≥ 0.55h → wait 0.05h = 180 s
        Assert.Equal(TimeSpan.FromSeconds(180), RedisRateLimiter.RetryAfter(10, 0, 20, hour, 1_800_000));
        Assert.True(RedisRateLimiter.RetryAfter(10, 10, 10, hour, 0) >= TimeSpan.FromSeconds(1));
    }
}
