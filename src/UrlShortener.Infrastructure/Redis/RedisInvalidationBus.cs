using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Application.Redirects;

namespace UrlShortener.Infrastructure.Redis;

/// <summary>Fan-out of L1 invalidations over Redis pub/sub (regional). Cross-region fan-out: docs/caching.md.</summary>
/// <remarks>
/// The publish goes through the same timeout + breaker as every other request-path Redis call. Without it, a create
/// during a Redis network partition waited for the multiplexer's own async timeout (5 s) and the client timed out,
/// although the mapping was already durable (chaos experiment redis-partition, docs/performance-report.md §11).
/// </remarks>
internal sealed class RedisInvalidationPublisher(IConnectionMultiplexer redis, IOptions<RedisOptions> options, RedisResilience resilience) : IInvalidationPublisher
{
    public async Task PublishAsync(LinkInvalidation inv) =>
        await resilience.Pipeline.ExecuteAsync(
            async ct => await redis.GetSubscriber().PublishAsync(Channel(options.Value), Format(inv)).WaitAsync(ct).ConfigureAwait(false))
            .ConfigureAwait(false);

    internal static RedisChannel Channel(RedisOptions o) => RedisChannel.Literal(o.KeyPrefix + "invalidations");

    internal static string Format(LinkInvalidation inv) =>
        string.Create(CultureInfo.InvariantCulture, $"{(byte)inv.State}|{inv.Version}|{inv.Code}");

    internal static LinkInvalidation? Parse(string raw)
    {
        var parts = raw.Split('|', 3);
        return parts.Length == 3 && byte.TryParse(parts[0], out var s) && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var v)
            ? new LinkInvalidation(parts[2], v, (CachedState)s)
            : null;
    }
}

/// <summary>
/// Runs in every redirect instance. Applies invalidations to the L1 cache. If the subscription
/// connection drops, messages may be lost, so L1 is cleared on reconnect (bounded staleness = L1 TTL
/// while disconnected).
/// </summary>
internal sealed class RedisInvalidationSubscriber(
    IConnectionMultiplexer redis,
    IOptions<RedisOptions> options,
    HotKeyCache local,
    AppMetrics metrics,
    ILogger<RedisInvalidationSubscriber> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        redis.ConnectionRestored += (_, _) =>
        {
            local.Clear();
            logger.LogInformation("Redis connection restored; cleared L1 cache");
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await redis.GetSubscriber().SubscribeAsync(RedisInvalidationPublisher.Channel(options.Value), (_, message) =>
                {
                    if (RedisInvalidationPublisher.Parse(message.ToString()) is { } inv)
                    {
                        local.Apply(inv);
                        metrics.InvalidationsReceived.Add(1);
                    }
                }).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Invalidation subscribe failed ({Error}); retrying", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
        }
    }
}
