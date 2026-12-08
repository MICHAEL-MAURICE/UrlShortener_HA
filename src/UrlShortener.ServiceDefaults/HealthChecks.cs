using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using StackExchange.Redis;
using UrlShortener.Infrastructure.DynamoDb;
using UrlShortener.Infrastructure.Kafka;

namespace UrlShortener.ServiceDefaults;

/// <summary>Readiness: can this instance answer authoritatively? (A cheap GetItem on the lease key.)</summary>
public sealed class DynamoHealthCheck(IAmazonDynamoDB db, IOptions<DynamoOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await db.GetItemAsync(new GetItemRequest
            {
                TableName = options.Value.TableName,
                Key = new Dictionary<string, AttributeValue> { ["short_code"] = new() { S = "~health" } },
            }, cts.Token);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("DynamoDB unreachable", ex);
        }
    }
}

/// <summary>Redis down is Degraded, not Unhealthy: redirects keep working from DynamoDB.</summary>
public sealed class RedisHealthCheck(IConnectionMultiplexer redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await redis.GetDatabase().PingAsync().WaitAsync(TimeSpan.FromSeconds(1), ct);
            return HealthCheckResult.Healthy();
        }
        catch (Exception)
        {
            return HealthCheckResult.Degraded("Redis unreachable; serving from the mapping store");
        }
    }
}

public sealed class PostgresHealthCheck(NpgsqlDataSource ds) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await using var cmd = ds.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(cts.Token);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL unreachable", ex);
        }
    }
}

public sealed class KafkaConsumerHealthCheck(KafkaClickConsumer consumer) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(consumer.Healthy
            ? HealthCheckResult.Healthy($"lag={consumer.Lag}")
            : HealthCheckResult.Unhealthy("Click batches are failing repeatedly"));
}
