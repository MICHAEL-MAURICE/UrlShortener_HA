using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace UrlShortener.Infrastructure.DynamoDb;

/// <summary>Idempotent table creation and lease seeding (local/dev). Production uses Terraform.</summary>
public static class DynamoSchema
{
    public static async Task EnsureTableAsync(IAmazonDynamoDB db, string table, CancellationToken ct)
    {
        try
        {
            await db.DescribeTableAsync(table, ct).ConfigureAwait(false);
            return;
        }
        catch (ResourceNotFoundException)
        {
        }

        try
        {
            await db.CreateTableAsync(new CreateTableRequest
            {
                TableName = table,
                AttributeDefinitions = [new AttributeDefinition("short_code", ScalarAttributeType.S)],
                KeySchema = [new KeySchemaElement("short_code", KeyType.HASH)],
                BillingMode = BillingMode.PAY_PER_REQUEST,
                StreamSpecification = new StreamSpecification { StreamEnabled = true, StreamViewType = StreamViewType.NEW_AND_OLD_IMAGES },
            }, ct).ConfigureAwait(false);
        }
        catch (ResourceInUseException)
        {
            // created concurrently
        }

        for (var i = 0; i < 60; i++)
        {
            var d = await db.DescribeTableAsync(table, ct).ConfigureAwait(false);
            if (d.Table.TableStatus == TableStatus.ACTIVE)
            {
                return;
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Seeds the lease only if absent, so re-running init never steals it back after a failover.</summary>
    public static async Task<bool> SeedLeaseAsync(IAmazonDynamoDB db, string table, string region, CancellationToken ct)
    {
        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = table,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["short_code"] = new() { S = DynamoWriteLease.LeaseKey },
                    ["holder"] = new() { S = region },
                    ["epoch"] = new() { N = "1" },
                    ["since"] = new() { S = DynamoLinkStore.Format(DateTimeOffset.UnixEpoch) },
                },
                ConditionExpression = "attribute_not_exists(short_code)",
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>Failover drill: move the lease to another region and bump the epoch.</summary>
    public static async Task MoveLeaseAsync(IAmazonDynamoDB db, string table, string newHolder, DateTimeOffset now, CancellationToken ct)
    {
        await db.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = table,
            Key = DynamoLinkStore.Key(DynamoWriteLease.LeaseKey),
            UpdateExpression = "SET holder = :h, epoch = epoch + :one, since = :s",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":h"] = new() { S = newHolder },
                [":one"] = new() { N = "1" },
                [":s"] = new() { S = DynamoLinkStore.Format(now) },
            },
        }, ct).ConfigureAwait(false);
    }
}
