using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using UrlShortener.Infrastructure;
using UrlShortener.Infrastructure.DynamoDb;

namespace UrlShortener.IntegrationTests;

/// <summary>
/// Integration tests run the real hosts in-process (WebApplicationFactory) against REAL infrastructure:
/// DynamoDB Local, Redis, PostgreSQL and Redpanda from docker compose. Start them first:
///   docker compose up -d redis postgres dynamodb redpanda init
/// Each fixture uses its own Redis key prefix so caches, quotas and pub/sub are isolated per test class.
/// </summary>
public static class TestEnv
{
    public const string Dynamo = "http://localhost:8000";
    public const string Redis = "localhost:6379";
    public const string Postgres = "Host=localhost;Database=urlshortener;Username=app;Password=app-local-only;Gss Encryption Mode=Disable";
    public const string EdgeSecret = "test-edge-secret";

    public static Dictionary<string, string?> Settings(string prefix) => new()
    {
        ["DynamoDb:ServiceUrl"] = Dynamo,
        ["DynamoDb:TableName"] = "url_mappings",
        ["DynamoDb:TimeoutMs"] = "2000",
        ["Redis:ConnectionString"] = Redis,
        ["Redis:KeyPrefix"] = prefix,
        ["Postgres:ConnectionString"] = Postgres,
        ["Kafka:BootstrapServers"] = "localhost:19092",
        ["Region:Name"] = "local-1",
        ["Region:PromotionDelay"] = "00:00:00",
        ["Edge:Mode"] = "None",
        ["Edge:OriginSecret"] = EdgeSecret,
        ["Links:PublicBaseUrl"] = "https://sho.rt",
        ["Links:MinExpiry"] = "00:00:01",
        ["Quotas:AnonymousPerHour"] = "1000",
        ["Quotas:RegisteredPerHour"] = "1000",
        ["Cache:HotKeyThreshold"] = "1",
        ["Abuse:BlockedDomains:0"] = "malware.test",
        ["Analytics:VisitorHashKey"] = "integration-test-key",
        ["Maintenance:Enabled"] = "false",
    };

    public static async Task EnsureInfrastructureAsync()
    {
        try
        {
            using var dynamo = DependencyInjection.CreateDynamoClient(new DynamoOptions { ServiceUrl = Dynamo, TimeoutMs = 3000 });
            await dynamo.DescribeTableAsync("url_mappings");
            await using var mux = await ConnectionMultiplexer.ConnectAsync(Redis);
            await mux.GetDatabase().PingAsync();
            await using var ds = NpgsqlDataSource.Create(Postgres);
            await using var cmd = ds.CreateCommand("SELECT count(*) FROM users");
            await cmd.ExecuteScalarAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Integration infrastructure is not running. Start it with: docker compose up -d redis postgres dynamodb redpanda init", ex);
        }
    }

    public static string Unique(string prefix = "it") => $"{prefix}{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 12, 32)];
}

public sealed class HostFactory<TEntry>(Dictionary<string, string?> settings, Action<IServiceCollection>? services = null)
    : WebApplicationFactory<TEntry> where TEntry : class
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings));
        if (services is not null)
        {
            builder.ConfigureTestServices(services);
        }
    }
}

public sealed class ApiClient(HttpClient http)
{
    public HttpClient Http => http;

    public Task<HttpResponseMessage> ShortenAsync(object body, string? apiKey = null) => SendJson(HttpMethod.Post, "/api/v1/shorten", body, apiKey);

    public async Task<HttpResponseMessage> SendJson(HttpMethod method, string path, object? body, string? apiKey = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        if (apiKey is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        return await http.SendAsync(request);
    }

    public async Task<string> CreateAsync(string longUrl, string? apiKey = "dev-key-alice", string? alias = null, long? expiresIn = null)
    {
        var response = await ShortenAsync(new Dictionary<string, object?> { ["long_url"] = longUrl, ["custom_alias"] = alias, ["expires_in_seconds"] = expiresIn }, apiKey);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.Created, $"create failed: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("short_code").GetString()!;
    }

    public static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
}
