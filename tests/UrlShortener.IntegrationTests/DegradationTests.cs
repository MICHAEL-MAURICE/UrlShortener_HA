using System.Net;
using UrlShortener.Api.Host;
using UrlShortener.Redirect.Host;

namespace UrlShortener.IntegrationTests;

public class DegradationTests : IAsyncLifetime
{
    private readonly string _prefix = $"dg{Guid.NewGuid():N}"[..10] + ":";
    private HostFactory<CallerResolver> _api = null!;
    private ApiClient _client = null!;

    public async Task InitializeAsync()
    {
        await TestEnv.EnsureInfrastructureAsync();
        _api = new HostFactory<CallerResolver>(TestEnv.Settings(_prefix));
        _client = new ApiClient(_api.CreateClient());
    }

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private HostFactory<EdgeTrust> RedirectWith(Action<Dictionary<string, string?>> tweak)
    {
        var s = TestEnv.Settings(_prefix);
        tweak(s);
        return new HostFactory<EdgeTrust>(s);
    }

    [Fact]
    public async Task Redis_outage_keeps_redirects_working_from_dynamodb_and_reports_degraded()
    {
        var code = await _client.CreateAsync("https://example.com/redis-down");
        await using var redirect = RedirectWith(s => s["Redis:ConnectionString"] = "localhost:6399,connectTimeout=200");
        var http = redirect.CreateClient(new() { AllowAutoRedirect = false });

        for (var i = 0; i < 25; i++) // enough calls to trip the circuit breaker
        {
            var r = await http.GetAsync("/" + code);
            Assert.Equal(HttpStatusCode.Found, r.StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/missing99")).StatusCode); // authoritative miss still 404
        var ready = await http.GetAsync("/healthz/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Contains("Degraded", await ready.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Mapping_store_and_redis_outage_is_503_never_404()
    {
        await using var redirect = RedirectWith(s =>
        {
            s["Redis:ConnectionString"] = "localhost:6399,connectTimeout=200";
            s["DynamoDb:ServiceUrl"] = "http://localhost:8999";
            s["DynamoDb:TimeoutMs"] = "200";
        });
        var http = redirect.CreateClient(new() { AllowAutoRedirect = false });
        var r = await http.GetAsync("/abc1234");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal("1", r.Headers.RetryAfter!.ToString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/healthz/ready")).StatusCode);
    }

    [Fact]
    public async Task Anonymous_quota_returns_429_with_retry_after()
    {
        var s = TestEnv.Settings($"q{Guid.NewGuid():N}"[..10] + ":");
        s["Quotas:AnonymousPerHour"] = "2";
        await using var api = new HostFactory<CallerResolver>(s);
        var client = new ApiClient(api.CreateClient());
        Assert.Equal(HttpStatusCode.Created, (await client.ShortenAsync(new { long_url = "https://example.com/1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.ShortenAsync(new { long_url = "https://example.com/2" })).StatusCode);
        var third = await client.ShortenAsync(new { long_url = "https://example.com/3" });
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.True(third.Headers.RetryAfter!.Delta!.Value.TotalSeconds >= 1);
        Assert.Equal("quota_exceeded", (await ApiClient.Json(third)).GetProperty("code").GetString());
        // Registered users have their own bucket
        Assert.Equal(HttpStatusCode.Created, (await client.ShortenAsync(new { long_url = "https://example.com/4" }, "dev-key-premium")).StatusCode);
    }

    [Fact]
    public async Task Region_without_the_write_lease_refuses_writes_with_503()
    {
        var s = TestEnv.Settings(_prefix);
        s["Region:Name"] = "us-west-2";
        await using var api = new HostFactory<CallerResolver>(s);
        var r = await new ApiClient(api.CreateClient()).ShortenAsync(new { long_url = "https://example.com/fenced" }, "dev-key-alice");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal("not_write_region", (await ApiClient.Json(r)).GetProperty("code").GetString());
        Assert.NotNull(r.Headers.RetryAfter);
    }

    [Fact]
    public async Task Id_allocator_outage_fails_creation_with_503_but_aliases_and_redirects_continue()
    {
        var s = TestEnv.Settings(_prefix);
        s["Postgres:ConnectionString"] = "Host=localhost;Port=5499;Database=x;Username=x;Password=x;Timeout=1";
        s["Edge:Mode"] = "None";
        await using var api = new HostFactory<CallerResolver>(s);
        var client = new ApiClient(api.CreateClient());
        var generated = await client.ShortenAsync(new { long_url = "https://example.com/no-ids" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, generated.StatusCode);
        Assert.Equal("id_allocation_unavailable", (await ApiClient.Json(generated)).GetProperty("code").GetString());

        var alias = TestEnv.Unique("noid-");
        Assert.Equal(HttpStatusCode.Created, (await client.ShortenAsync(new { long_url = "https://example.com/alias-ok", custom_alias = alias })).StatusCode);
    }
}
