using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Infrastructure.Geo;
using UrlShortener.Infrastructure.Postgres;

namespace UrlShortener.IntegrationTests;

public class AnalyticsReplayTests : IAsyncLifetime
{
    private NpgsqlDataSource _ds = null!;

    public async Task InitializeAsync()
    {
        await TestEnv.EnsureInfrastructureAsync();
        _ds = NpgsqlDataSource.Create(TestEnv.Postgres);
    }

    public async Task DisposeAsync() => await _ds.DisposeAsync();

    [Fact]
    public async Task Replayed_stream_batches_do_not_change_reported_counts()
    {
        var time = TimeProvider.System;
        var options = Options.Create(new AnalyticsOptions { VisitorHashKey = "replay-test" });
        var metrics = new AppMetrics(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
        var countries = new CidrCountryResolver(Options.Create(new GeoOptions { Ranges = ["203.0.113.0/24=AU"] }));
        var processor = new ClickProcessor(new PgClickSink(_ds, metrics), new ClickEnricher(countries), options, time, metrics, NullLogger<ClickProcessor>.Instance);
        var factory = new ClickEventFactory(options, time);
        var code = TestEnv.Unique("an");

        // 300 clicks from 100 IPs × 2 user agents = 200 distinct visitors (visitor = IP + UA); mixed edge-provided and IP-derived country.
        var events = Enumerable.Range(0, 300).Select(i => factory.Create(code, $"{code}-evt-{i}", "edge", i % 2 == 0 ? "hit" : "miss",
            IPAddress.Parse($"203.0.113.{i % 100}"), i % 3 == 0 ? "Mozilla/5.0 (iPhone) Mobile" : "Mozilla/5.0 (Windows NT 10.0)",
            i % 4 == 0 ? "https://news.example/a" : null, i % 5 == 0 ? "DE" : null, false)).ToList();

        var first = await processor.ProcessAsync(events, default);
        var replay = await processor.ProcessAsync(events, default);                 // full replay (offset reset)
        var partial = await processor.ProcessAsync(events.Take(50).ToList(), default); // redelivered batch after a crash

        Assert.Equal(300, first.Inserted);
        Assert.Equal(0, replay.Inserted);
        Assert.Equal(300, replay.Duplicates);
        Assert.Equal(0, partial.Inserted);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var stats = await new PgStatsReader(_ds).ReadAsync(code, today.AddDays(-1), today, StatsGranularity.Hour, 20, default);
        Assert.Equal(300, stats.TotalClicks);
        Assert.InRange(stats.UniqueClicks, 190, 210); // HLL estimate of 200 true uniques
        Assert.Equal(300, stats.Series.Sum(p => p.Clicks));
        Assert.Equal(60, stats.ByCountry.Single(b => b.Key == "DE").Clicks);
        Assert.Equal(240, stats.ByCountry.Single(b => b.Key == "AU").Clicks);
        Assert.Equal(100, stats.ByDevice.Single(b => b.Key == "mobile").Clicks);
        Assert.Equal(75, stats.ByReferrer.Single(b => b.Key == "news.example").Clicks);
    }
}
