using System.Net;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using UrlShortener.Analytics.Worker;
using UrlShortener.Api.Host;
using UrlShortener.Application.Abstractions;
using UrlShortener.Domain.Links;
using UrlShortener.Redirect.Host;

namespace UrlShortener.IntegrationTests;

/// <summary>
/// Cross-region invalidation path: a status change that arrives through DynamoDB replication (simulated here by
/// writing the store directly, with no API-side propagation) must reach the regional Redis and every L1 through
/// the region's own DynamoDB Streams replica.
/// </summary>
public class StreamInvalidationTests : IAsyncLifetime
{
    private readonly string _prefix = $"si{Guid.NewGuid():N}"[..10] + ":";
    private HostFactory<CallerResolver> _api = null!;
    private HostFactory<EdgeTrust> _redirect = null!;
    private HostFactory<MaintenanceService> _worker = null!;

    public async Task InitializeAsync()
    {
        await TestEnv.EnsureInfrastructureAsync();
        _api = new HostFactory<CallerResolver>(TestEnv.Settings(_prefix));
        _redirect = new HostFactory<EdgeTrust>(TestEnv.Settings(_prefix));
        var worker = TestEnv.Settings(_prefix);
        worker["StreamInvalidator:Enabled"] = "true";
        worker["StreamInvalidator:PollInterval"] = "00:00:00.200";
        worker["Kafka:ConsumerEnabled"] = "false";
        _worker = new HostFactory<MaintenanceService>(worker);
        _ = _worker.Services; // start hosted services
        await Task.Delay(TimeSpan.FromSeconds(3)); // leadership + shard iterators at LATEST
    }

    public async Task DisposeAsync()
    {
        await _worker.DisposeAsync();
        await _redirect.DisposeAsync();
        await _api.DisposeAsync();
    }

    [Fact]
    public async Task Replicated_disable_reaches_regional_redis_and_L1_via_the_stream()
    {
        var client = new ApiClient(_api.CreateClient());
        var http = _redirect.CreateClient(new() { AllowAutoRedirect = false });
        var code = await client.CreateAsync("https://example.com/replicated-disable");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Found, (await http.GetAsync("/" + code)).StatusCode);
        }

        var redis = _api.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        Assert.StartsWith("1|A|", (await redis.StringGetAsync(_prefix + "l:" + code)).ToString());

        // "Replicated" change: only the store is written. No Redis tombstone, no pub/sub from this call.
        var store = _api.Services.GetRequiredService<ILinkStore>();
        var updated = await store.TransitionAsync(code, LinkStatus.Disabled, "replicated", 1, DateTimeOffset.UtcNow, false, default);
        Assert.NotNull(updated);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        string value;
        do
        {
            await Task.Delay(100);
            value = (await redis.StringGetAsync(_prefix + "l:" + code)).ToString();
        } while (!value.StartsWith("2|I|", StringComparison.Ordinal) && DateTime.UtcNow < deadline);

        Assert.StartsWith("2|I|", value);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/" + code)).StatusCode);
    }
}
