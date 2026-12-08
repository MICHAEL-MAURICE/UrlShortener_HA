using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;

namespace UrlShortener.Infrastructure.DynamoDb;

/// <summary>
/// Local emulation of the write-primary authority. In production the authority is a Route 53 ARC
/// routing control (a 5-region quorum cluster), not a replicated item — see docs/adr/0004.
/// The item lives under a key that can never be a short code ('~' is not a legal code character):
///   { short_code: "~write-lease", holder: "us-east-1", epoch: 3, since: "2026-11-18T10:00:00.000Z" }
/// Rules: answers are cached for LeaseCacheTtl; if the lease cannot be re-confirmed for
/// LeaseMaxStaleness the region fails closed; a newly promoted region only writes once
/// PromotionDelay (> LeaseMaxStaleness of the old primary) has elapsed since the flip.
/// </summary>
internal sealed class DynamoWriteLease(
    IAmazonDynamoDB db,
    IOptions<DynamoOptions> dynamo,
    IOptions<RegionOptions> region,
    TimeProvider time,
    ILogger<DynamoWriteLease> logger) : IWriteLease
{
    public const string LeaseKey = "~write-lease";
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private (WriteLeaseState State, DateTimeOffset ConfirmedAt)? _cached;

    public async ValueTask<WriteLeaseState> GetAsync(CancellationToken ct)
    {
        var o = region.Value;
        if (!o.WriteFencingEnabled)
        {
            return new WriteLeaseState(true, o.Name, 1);
        }

        var now = time.GetUtcNow();
        if (_cached is { } c && now - c.ConfirmedAt < o.LeaseCacheTtl)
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

            var response = await db.GetItemAsync(new GetItemRequest
            {
                TableName = dynamo.Value.TableName,
                Key = DynamoLinkStore.Key(LeaseKey),
                ConsistentRead = true,
            }, ct).ConfigureAwait(false);

            WriteLeaseState state;
            if (response.Item is not { Count: > 0 } item)
            {
                state = new WriteLeaseState(false, "(none)", 0);
            }
            else
            {
                var holder = item["holder"].S;
                var epoch = long.Parse(item["epoch"].N);
                var since = DynamoLinkStore.Parse(item["since"].S);
                var held = holder == o.Name && time.GetUtcNow() - since >= o.PromotionDelay;
                state = new WriteLeaseState(held, holder, epoch);
            }

            _cached = (state, time.GetUtcNow());
            return state;
        }
        catch (Exception ex) when (DynamoLinkStore.IsInfrastructureFailure(ex, ct))
        {
            // Fail closed once the last confirmation is too old.
            if (_cached is { } last && time.GetUtcNow() - last.ConfirmedAt < o.LeaseMaxStaleness)
            {
                return last.State;
            }

            logger.LogWarning("Write lease could not be confirmed; failing closed");
            throw new DataStoreUnavailableException("Write lease unavailable", ex);
        }
        finally
        {
            _refresh.Release();
        }
    }
}
