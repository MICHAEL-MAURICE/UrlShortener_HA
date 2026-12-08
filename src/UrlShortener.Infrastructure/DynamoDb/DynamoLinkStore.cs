using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Links;

namespace UrlShortener.Infrastructure.DynamoDb;

/// <summary>
/// Mapping store. Table: PK short_code (S), on-demand capacity, global table in production.
/// Uniqueness for generated codes AND aliases is one primitive: PutItem with
/// attribute_not_exists(short_code). Exactly one concurrent writer can win a key; tombstones
/// (disabled/deleted/archived items) keep owning their key forever.
/// </summary>
internal sealed class DynamoLinkStore(IAmazonDynamoDB db, IOptions<DynamoOptions> options) : ILinkStore
{
    private const string Pk = "short_code";
    private readonly string _table = options.Value.TableName;

    public async Task<LinkMapping?> GetAsync(string code, bool consistentRead, CancellationToken ct)
    {
        try
        {
            var response = await db.GetItemAsync(new GetItemRequest
            {
                TableName = _table,
                Key = Key(code),
                ConsistentRead = consistentRead,
            }, ct).ConfigureAwait(false);

            return response.Item is { Count: > 0 } item ? FromItem(item) : null;
        }
        catch (Exception ex) when (IsInfrastructureFailure(ex, ct))
        {
            throw new DataStoreUnavailableException("DynamoDB GetItem failed", ex);
        }
    }

    public async Task<ReserveOutcome> TryReserveAsync(LinkMapping mapping, CancellationToken ct)
    {
        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = _table,
                Item = ToItem(mapping),
                ConditionExpression = "attribute_not_exists(short_code)",
                ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD,
            }, ct).ConfigureAwait(false);
            return ReserveOutcome.Reserved;
        }
        catch (ConditionalCheckFailedException ex)
        {
            // A timed-out attempt may have succeeded before the SDK retried it; the retry then fails its own
            // condition against the item the first attempt wrote. That item is ours: report success, otherwise a
            // generated code would be orphaned and an alias owner would be told "409 alias taken" (found under load).
            var existing = ex.Item is { Count: > 0 } ? ex.Item : await ReadConsistentAsync(mapping.ShortCode, ct).ConfigureAwait(false);
            return existing is not null && IsSameReservation(FromItem(existing), mapping) ? ReserveOutcome.Reserved : ReserveOutcome.CodeTaken;
        }
        catch (Exception ex) when (IsInfrastructureFailure(ex, ct))
        {
            throw new DataStoreUnavailableException("DynamoDB PutItem failed", ex);
        }
    }

    public async Task<LinkMapping?> TransitionAsync(string code, LinkStatus to, string? reason, long expectedVersion,
        DateTimeOffset now, bool clearLongUrl, CancellationToken ct)
    {
        var update = "SET #st = :st, is_active = :active, version = version + :one, updated_at = :now, status_reason = :reason";
        if (clearLongUrl)
        {
            update += " REMOVE long_url";
        }

        try
        {
            var response = await db.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = _table,
                Key = Key(code),
                UpdateExpression = update,
                ConditionExpression = "attribute_exists(short_code) AND version = :expected",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#st"] = "status" },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":st"] = new() { S = to.ToString() },
                    [":active"] = new() { BOOL = to == LinkStatus.Active },
                    [":one"] = new() { N = "1" },
                    [":now"] = new() { S = Format(now) },
                    [":reason"] = new() { S = reason ?? "none" },
                    [":expected"] = new() { N = expectedVersion.ToString(CultureInfo.InvariantCulture) },
                },
                ReturnValues = ReturnValue.ALL_NEW,
            }, ct).ConfigureAwait(false);
            return FromItem(response.Attributes);
        }
        catch (ConditionalCheckFailedException)
        {
            return null;
        }
        catch (Exception ex) when (IsInfrastructureFailure(ex, ct))
        {
            throw new DataStoreUnavailableException("DynamoDB UpdateItem failed", ex);
        }
    }

    private async Task<Dictionary<string, AttributeValue>?> ReadConsistentAsync(string code, CancellationToken ct)
    {
        var r = await db.GetItemAsync(new GetItemRequest { TableName = _table, Key = Key(code), ConsistentRead = true }, ct).ConfigureAwait(false);
        return r.Item is { Count: > 0 } ? r.Item : null;
    }

    /// <summary>Same request's write (created_at has ms precision; together with URL/owner/region this identifies it).</summary>
    internal static bool IsSameReservation(LinkMapping existing, LinkMapping attempted) =>
        existing.Version == 1 && existing.Status == LinkStatus.Active &&
        existing.CreatedAt == attempted.CreatedAt && existing.LongUrl == attempted.LongUrl &&
        existing.UserId == attempted.UserId && existing.IsCustom == attempted.IsCustom && existing.CreatedRegion == attempted.CreatedRegion;

    internal static Dictionary<string, AttributeValue> Key(string code) => new() { [Pk] = new AttributeValue { S = code } };

    internal static Dictionary<string, AttributeValue> ToItem(LinkMapping m)
    {
        var item = new Dictionary<string, AttributeValue>
        {
            [Pk] = new() { S = m.ShortCode },
            ["created_at"] = new() { S = Format(m.CreatedAt) },
            ["is_custom"] = new() { BOOL = m.IsCustom },
            ["is_active"] = new() { BOOL = m.IsActive },
            ["status"] = new() { S = m.Status.ToString() },
            ["version"] = new() { N = m.Version.ToString(CultureInfo.InvariantCulture) },
            ["updated_at"] = new() { S = Format(m.UpdatedAt) },
        };
        if (m.LongUrl is not null) item["long_url"] = new() { S = m.LongUrl };
        if (m.ExpiresAt is { } e) item["expires_at"] = new() { S = Format(e) };
        if (m.UserId is not null) item["user_id"] = new() { S = m.UserId };
        if (m.CreatedRegion is not null) item["created_region"] = new() { S = m.CreatedRegion };
        if (m.StatusReason is not null) item["status_reason"] = new() { S = m.StatusReason };
        return item;
    }

    internal static LinkMapping FromItem(Dictionary<string, AttributeValue> item) => new(
        item[Pk].S,
        Str(item, "long_url"),
        Parse(item["created_at"].S),
        Str(item, "expires_at") is { } e ? Parse(e) : null,
        Str(item, "user_id"),
        item.TryGetValue("is_custom", out var c) && c.BOOL == true,
        Enum.Parse<LinkStatus>(item["status"].S),
        long.Parse(item["version"].N, CultureInfo.InvariantCulture),
        Parse(item["updated_at"].S),
        Str(item, "created_region"),
        Str(item, "status_reason") is "none" ? null : Str(item, "status_reason"));

    internal static string Format(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    internal static DateTimeOffset Parse(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static string? Str(Dictionary<string, AttributeValue> item, string name) =>
        item.TryGetValue(name, out var v) ? v.S : null;

    internal static bool IsInfrastructureFailure(Exception ex, CancellationToken ct) =>
        ex is AmazonServiceException or AmazonClientException or HttpRequestException or IOException or TimeoutException ||
        (ex is OperationCanceledException && !ct.IsCancellationRequested); // SDK timeout surfaces as cancellation
}
