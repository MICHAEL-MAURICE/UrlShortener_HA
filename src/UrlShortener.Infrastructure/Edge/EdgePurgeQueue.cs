using System.Net.Http.Json;
using System.Threading.Channels;
using Amazon.CloudFront;
using Amazon.CloudFront.Model;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;

namespace UrlShortener.Infrastructure.Edge;

internal interface IEdgePurgeBackend
{
    Task PurgeAsync(IReadOnlyCollection<string> paths, CancellationToken ct);
}

/// <summary>
/// Purge-failure policy: purges are batched and retried with exponential backoff until
/// Cache:EdgeMaxTtl has elapsed since the disable. After that no purge is needed, because the
/// edge can no longer hold the response (s-maxage ≤ EdgeMaxTtl). So the maximum edge stale window
/// is EdgeMaxTtl even if every purge fails; failures are counted and alerted on.
/// </summary>
internal sealed class EdgePurgeQueue(
    IEdgePurgeBackend backend,
    IOptions<EdgeOptions> edge,
    IOptions<CacheOptions> cache,
    TimeProvider time,
    AppMetrics metrics,
    ILogger<EdgePurgeQueue> logger) : BackgroundService, IEdgeCachePurger
{
    private readonly Channel<(string Code, DateTimeOffset RequestedAt)> _queue =
        Channel.CreateBounded<(string, DateTimeOffset)>(new BoundedChannelOptions(100_000) { FullMode = BoundedChannelFullMode.DropWrite });

    public void RequestPurge(string code)
    {
        if (edge.Value.Mode == EdgeMode.None)
        {
            return;
        }

        if (!_queue.Writer.TryWrite((code, time.GetUtcNow())))
        {
            metrics.EdgePurges.Add(1, new KeyValuePair<string, object?>("result", "queue_full"));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = _queue.Reader;
        while (await reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
        {
            await Task.Delay(edge.Value.BatchWindowMs, stoppingToken).ConfigureAwait(false);
            var batch = new List<(string Code, DateTimeOffset RequestedAt)>();
            while (batch.Count < 3000 && reader.TryRead(out var item))
            {
                batch.Add(item);
            }

            _ = PurgeWithRetryAsync(batch, stoppingToken);
        }
    }

    private async Task PurgeWithRetryAsync(List<(string Code, DateTimeOffset RequestedAt)> batch, CancellationToken ct)
    {
        var deadline = batch.Min(b => b.RequestedAt) + cache.Value.EdgeMaxTtl;
        var paths = batch.Select(b => "/" + b.Code).Distinct(StringComparer.Ordinal).ToList();
        var delay = TimeSpan.FromMilliseconds(500);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await backend.PurgeAsync(paths, ct).ConfigureAwait(false);
                var now = time.GetUtcNow();
                foreach (var b in batch)
                {
                    metrics.EdgePurgeDelay.Record((now - b.RequestedAt).TotalMilliseconds);
                }

                metrics.EdgePurges.Add(batch.Count, new KeyValuePair<string, object?>("result", "ok"));
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (time.GetUtcNow() + delay > deadline)
                {
                    // Bound reached: every cached copy has expired by now (s-maxage ≤ EdgeMaxTtl).
                    metrics.EdgePurges.Add(batch.Count, new KeyValuePair<string, object?>("result", "gave_up_ttl_bound"));
                    logger.LogError(ex, "Edge purge failed after {Attempts} attempts; staleness bounded by EdgeMaxTtl", attempt);
                    return;
                }

                metrics.EdgePurges.Add(batch.Count, new KeyValuePair<string, object?>("result", "retry"));
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay *= 2;
            }
        }
    }
}

internal sealed class NoopEdgePurgeBackend : IEdgePurgeBackend
{
    public Task PurgeAsync(IReadOnlyCollection<string> paths, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Local edge emulator purge API (POST /_edge/invalidate).</summary>
internal sealed class EmulatorEdgePurgeBackend(HttpClient http, IOptions<EdgeOptions> options) : IEdgePurgeBackend
{
    public async Task PurgeAsync(IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, options.Value.EmulatorPurgeUrl)
        {
            Content = JsonContent.Create(new { paths }),
        };
        request.Headers.Authorization = new("Bearer", options.Value.EmulatorPurgeToken);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}

/// <summary>Production: CloudFront CreateInvalidation (paths are case-sensitive, matching the cache key).</summary>
internal sealed class CloudFrontEdgePurgeBackend(IAmazonCloudFront cloudFront, IOptions<EdgeOptions> options) : IEdgePurgeBackend
{
    public Task PurgeAsync(IReadOnlyCollection<string> paths, CancellationToken ct) =>
        cloudFront.CreateInvalidationAsync(new CreateInvalidationRequest
        {
            DistributionId = options.Value.CloudFrontDistributionId,
            InvalidationBatch = new InvalidationBatch
            {
                CallerReference = Guid.NewGuid().ToString("N"),
                Paths = new Paths { Quantity = paths.Count, Items = [.. paths] },
            },
        }, ct);
}
