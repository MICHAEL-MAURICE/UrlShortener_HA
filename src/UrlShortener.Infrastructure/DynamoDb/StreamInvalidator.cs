using System.Diagnostics.Metrics;
using Amazon.DynamoDBStreams;
using Amazon.DynamoDBStreams.Model;
using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Application.Redirects;
using UrlShortener.Infrastructure.Redis;

namespace UrlShortener.Infrastructure.DynamoDb;

public sealed class StreamInvalidatorOptions
{
    public const string Section = "StreamInvalidator";

    public bool Enabled { get; set; }
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan ShardRefreshInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan LeaderLeaseTtl { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// Regional cache invalidation driven by THIS region's DynamoDB Streams replica (global tables write stream records
/// for replicated changes in every replica region). For every mapping INSERT/MODIFY it writes the new state to the
/// regional Redis with the same version fence used everywhere else and publishes the L1 invalidation. This is what
/// makes a disable issued in region A stop redirects in region B within (replication lag + poll interval), and lets
/// a create in A overwrite a negative entry cached in B.
/// One poller per region (Redis leader lease): DynamoDB Streams allows ~2 concurrent readers per shard.
/// Restart semantics: shards are read from LATEST, so records written while no leader was running are not replayed;
/// staleness is then bounded by Cache:RedisPositiveTtl and alerted via urlshortener.invalidation.lag.
/// </summary>
internal sealed class StreamInvalidator(
    IAmazonDynamoDB db,
    IConnectionMultiplexer redis,
    ILinkCache cache,
    IInvalidationPublisher publisher,
    CacheTtlPolicy ttl,
    IOptions<DynamoOptions> dynamo,
    IOptions<RedisOptions> redisOptions,
    IOptions<StreamInvalidatorOptions> options,
    TimeProvider time,
    AppMetrics metrics,
    ILogger<StreamInvalidator> logger) : BackgroundService
{
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, string?> _iterators = new(StringComparer.Ordinal);
    private double _lagMs;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        metrics.Meter.CreateObservableGauge("urlshortener.invalidation.lag", () => Volatile.Read(ref _lagMs), "ms",
            "Age of the newest stream record applied to the regional cache (replication + processing delay)");
        var streams = CreateStreamsClient();
        var lockKey = redisOptions.Value.KeyPrefix + "stream-invalidator-leader";
        string? streamArn = null;
        var lastShardRefresh = DateTimeOffset.MinValue;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await HoldLeadershipAsync(lockKey))
                {
                    _iterators.Clear();
                    await Task.Delay(options.Value.LeaderLeaseTtl / 3, ct);
                    continue;
                }

                streamArn ??= (await db.DescribeTableAsync(dynamo.Value.TableName, ct)).Table.LatestStreamArn
                              ?? throw new InvalidOperationException("Streams are not enabled on the mapping table");
                if (time.GetUtcNow() - lastShardRefresh > options.Value.ShardRefreshInterval)
                {
                    await RefreshShardsAsync(streams, streamArn, ct);
                    lastShardRefresh = time.GetUtcNow();
                }

                foreach (var shardId in _iterators.Keys.ToList())
                {
                    await PollShardAsync(streams, shardId, ct);
                }

                await Task.Delay(options.Value.PollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Stream invalidator error ({Error}); retrying", ex.GetType().Name);
                streamArn = null;
                _iterators.Clear();
                lastShardRefresh = DateTimeOffset.MinValue;
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    private AmazonDynamoDBStreamsClient CreateStreamsClient()
    {
        var o = dynamo.Value;
        var config = new AmazonDynamoDBStreamsConfig { Timeout = TimeSpan.FromSeconds(5) };
        if (!string.IsNullOrEmpty(o.ServiceUrl))
        {
            config.ServiceURL = o.ServiceUrl;
            config.AuthenticationRegion = o.AwsRegion;
            return new AmazonDynamoDBStreamsClient(new BasicAWSCredentials(o.LocalAccessKey ?? "local", o.LocalSecretKey ?? "local"), config);
        }

        config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(o.AwsRegion);
        return new AmazonDynamoDBStreamsClient(config);
    }

    private async Task<bool> HoldLeadershipAsync(string key)
    {
        var dbr = redis.GetDatabase();
        var ttlSpan = options.Value.LeaderLeaseTtl;
        if (await dbr.StringSetAsync(key, _instance, ttlSpan, When.NotExists))
        {
            logger.LogInformation("Stream invalidator: acquired regional leadership");
            return true;
        }

        // Extend only if we are the holder (compare-and-expire).
        var extended = (int)await dbr.ScriptEvaluateAsync(
            "if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('PEXPIRE', KEYS[1], ARGV[2]) else return 0 end",
            [(RedisKey)key], [_instance, (long)ttlSpan.TotalMilliseconds]);
        return extended == 1;
    }

    private async Task RefreshShardsAsync(AmazonDynamoDBStreamsClient streams, string streamArn, CancellationToken ct)
    {
        string? last = null;
        do
        {
            var d = await streams.DescribeStreamAsync(new DescribeStreamRequest { StreamArn = streamArn, ExclusiveStartShardId = last }, ct);
            foreach (var shard in d.StreamDescription.Shards ?? [])
            {
                if (_iterators.ContainsKey(shard.ShardId))
                {
                    continue;
                }

                // New shards: TRIM_HORIZON for children discovered later (no gap after a split), LATEST on first start.
                var type = _iterators.Count == 0 ? ShardIteratorType.LATEST : ShardIteratorType.TRIM_HORIZON;
                if (shard.SequenceNumberRange?.EndingSequenceNumber is not null && type == ShardIteratorType.LATEST)
                {
                    continue; // closed shard on first start: nothing new will arrive there
                }

                var it = await streams.GetShardIteratorAsync(new GetShardIteratorRequest
                {
                    StreamArn = streamArn,
                    ShardId = shard.ShardId,
                    ShardIteratorType = type,
                }, ct);
                _iterators[shard.ShardId] = it.ShardIterator;
            }

            last = d.StreamDescription.LastEvaluatedShardId;
        } while (last is not null);
    }

    private async Task PollShardAsync(AmazonDynamoDBStreamsClient streams, string shardId, CancellationToken ct)
    {
        var iterator = _iterators[shardId];
        if (iterator is null)
        {
            _iterators.Remove(shardId); // shard closed and fully read
            return;
        }

        GetRecordsResponse response;
        try
        {
            response = await streams.GetRecordsAsync(new GetRecordsRequest { ShardIterator = iterator, Limit = 1000 }, ct);
        }
        catch (ExpiredIteratorException)
        {
            _iterators.Remove(shardId); // re-acquired on next shard refresh
            return;
        }

        foreach (var record in response.Records ?? [])
        {
            var image = record.Dynamodb?.NewImage;
            if (image is null || !image.TryGetValue("short_code", out var key) || key.S.StartsWith('~'))
            {
                continue; // deletes do not happen; '~' keys are control items (write lease)
            }

            var entry = CachedLink.From(DynamoLinkStore.FromItem(ToItem(image)));
            await cache.SetIfNotOlderAsync(entry, ttl.ForRedis(entry, time.GetUtcNow()));
            await publisher.PublishAsync(new LinkInvalidation(entry.Code, entry.Version, entry.State));
            metrics.InvalidationsReceived.Add(1, new KeyValuePair<string, object?>("source", "stream"));
            if (record.Dynamodb?.ApproximateCreationDateTime is { } created)
            {
                Volatile.Write(ref _lagMs, Math.Max(0, (time.GetUtcNow() - new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc))).TotalMilliseconds));
            }
        }

        _iterators[shardId] = response.NextShardIterator;
    }

    /// <summary>Stream images use their own AttributeValue type; the mapping item only has S, N and BOOL attributes.</summary>
    private static Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue> ToItem(Dictionary<string, AttributeValue> image) =>
        image.ToDictionary(kv => kv.Key, kv => new Amazon.DynamoDBv2.Model.AttributeValue { S = kv.Value.S, N = kv.Value.N, BOOL = kv.Value.BOOL });
}
