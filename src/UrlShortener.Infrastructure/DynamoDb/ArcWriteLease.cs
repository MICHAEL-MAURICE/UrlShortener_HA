using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Route53RecoveryCluster;
using Amazon.Route53RecoveryCluster.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;

namespace UrlShortener.Infrastructure.DynamoDb;

public sealed class ArcOptions
{
    public const string Section = "Region:Arc";

    /// <summary>Routing control that is ON only for the write-primary region.</summary>
    public string? RoutingControlArn { get; set; }

    /// <summary>ARC cluster data-plane endpoints ("https://host/|region"); any one of the five answers.</summary>
    public string[] ClusterEndpoints { get; set; } = [];
}

/// <summary>
/// Production write-lease authority: a Route 53 Application Recovery Controller routing control.
/// ARC's data plane is a 5-region cluster, so the answer does not depend on either the old or the new
/// primary region being healthy — unlike a value replicated inside the data store being fenced.
/// "Held" = routing control is On. The epoch (for the allocator's failover gap) is read from the lease
/// item, which the failover runbook bumps in the new region before turning the control on.
/// Fails closed exactly like <see cref="DynamoWriteLease"/>.
/// </summary>
internal sealed class ArcWriteLease(
    IAmazonDynamoDB db,
    IOptions<DynamoOptions> dynamo,
    IOptions<RegionOptions> region,
    IOptions<ArcOptions> arc,
    TimeProvider time,
    ILogger<ArcWriteLease> logger) : IWriteLease
{
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private (WriteLeaseState State, DateTimeOffset ConfirmedAt)? _cached;

    public async ValueTask<WriteLeaseState> GetAsync(CancellationToken ct)
    {
        var o = region.Value;
        if (_cached is { } c && time.GetUtcNow() - c.ConfirmedAt < o.LeaseCacheTtl)
        {
            return c.State;
        }

        await _refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cached is { } c2 && time.GetUtcNow() - c2.ConfirmedAt < o.LeaseCacheTtl)
            {
                return c2.State;
            }

            var on = await QueryArcAsync(ct).ConfigureAwait(false);
            var epoch = await ReadEpochAsync(ct).ConfigureAwait(false);
            var state = new WriteLeaseState(on, on ? o.Name : "(another region)", epoch);
            _cached = (state, time.GetUtcNow());
            return state;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (_cached is { } last && time.GetUtcNow() - last.ConfirmedAt < o.LeaseMaxStaleness)
            {
                return last.State;
            }

            logger.LogWarning("ARC routing control could not be read; failing closed");
            throw new DataStoreUnavailableException("Write lease unavailable", ex);
        }
        finally
        {
            _refresh.Release();
        }
    }

    private async Task<bool> QueryArcAsync(CancellationToken ct)
    {
        Exception? last = null;
        foreach (var endpoint in arc.Value.ClusterEndpoints.OrderBy(_ => Random.Shared.Next()))
        {
            var parts = endpoint.Split('|');
            try
            {
                using var client = new AmazonRoute53RecoveryClusterClient(new AmazonRoute53RecoveryClusterConfig
                {
                    ServiceURL = parts[0],
                    AuthenticationRegion = parts.Length > 1 ? parts[1] : null,
                    Timeout = TimeSpan.FromSeconds(1),
                    MaxErrorRetry = 0,
                });
                var response = await client.GetRoutingControlStateAsync(new GetRoutingControlStateRequest
                {
                    RoutingControlArn = arc.Value.RoutingControlArn,
                }, ct).ConfigureAwait(false);
                return response.RoutingControlState == RoutingControlState.On;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                last = ex; // try the next cluster endpoint
            }
        }

        throw new InvalidOperationException("No ARC cluster endpoint answered", last);
    }

    private async Task<long> ReadEpochAsync(CancellationToken ct)
    {
        var item = (await db.GetItemAsync(new GetItemRequest
        {
            TableName = dynamo.Value.TableName,
            Key = DynamoLinkStore.Key(DynamoWriteLease.LeaseKey),
            ConsistentRead = true,
        }, ct).ConfigureAwait(false)).Item;
        return item is { Count: > 0 } && item.TryGetValue("epoch", out var e) ? long.Parse(e.N) : 1;
    }
}
