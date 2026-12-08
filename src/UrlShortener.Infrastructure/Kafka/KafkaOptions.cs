namespace UrlShortener.Infrastructure.Kafka;

public sealed class KafkaOptions
{
    /// <summary>Applies security settings shared by producer, consumer and admin clients.</summary>
    public T Secure<T>(T config) where T : Confluent.Kafka.ClientConfig
    {
        config.SecurityProtocol = Enum.Parse<Confluent.Kafka.SecurityProtocol>(SecurityProtocol, ignoreCase: true);
        if (!string.IsNullOrEmpty(SaslMechanism))
        {
            config.SaslMechanism = Enum.Parse<Confluent.Kafka.SaslMechanism>(SaslMechanism, ignoreCase: true);
            config.SaslUsername = SaslUsername;
            config.SaslPassword = SaslPassword;
        }

        return config;
    }

    public const string Section = "Kafka";

    public string BootstrapServers { get; set; } = "localhost:9092";
    public string ClickTopic { get; set; } = "click-events";
    public int ClickTopicPartitions { get; set; } = 6;
    public string ConsumerGroup { get; set; } = "analytics-aggregator";

    /// <summary>
    /// Optional regex subscription (must start with '^'), e.g. "^([a-z0-9-]+\.)?click-events$" so workers in the
    /// primary region consume the local topic plus MSK-Replicator copies from other regions.
    /// </summary>
    public string? SubscribePattern { get; set; }

    /// <summary>
    /// Partition-key strategy for click events (measured trade-off, docs/performance-report.md):
    ///   0 → key = event_id: perfect spread, but every worker updates every link's aggregate rows → row-lock
    ///       contention, adding workers did not help (1→4 workers: 9.9k → 9.7k events/s);
    ///   1 → key = short_code: each link's aggregates are written by exactly one worker (no contention), but a
    ///       viral link is confined to one partition;
    ///   N → key = short_code#(hash(event_id) mod N): each link spans at most N partitions/workers.
    /// </summary>
    public int KeySpread { get; set; } = 1;

    public static string PartitionKey(int spread, string shortCode, string eventId) => spread switch
    {
        <= 0 => eventId,
        1 => shortCode,
        _ => string.Concat(shortCode, "#", ((uint)StringComparer.Ordinal.GetHashCode(eventId) % (uint)spread).ToString(System.Globalization.CultureInfo.InvariantCulture)),
    };

    /// <summary>Run the analytics consumer in this process. Only the region holding the Aurora writer runs it.</summary>
    public bool ConsumerEnabled { get; set; } = true;
    public string ClientId { get; set; } = "urlshortener";

    /// <summary>
    /// How long librdkafka keeps retrying a message before reporting it lost (counted as
    /// clicks.dropped{reason=delivery_failed}). Five minutes rides out a broker restart or a short MSK outage;
    /// the producer queue bounds below cap the memory this can hold (docs/performance-report.md §11.5).
    /// </summary>
    public int MessageTimeoutMs { get; set; } = 300_000;

    /// <summary>
    /// Producer queue bound in messages (librdkafka queue.buffering.max.messages). When it is full, new clicks are
    /// dropped and counted as clicks.dropped{reason=producer_queue_full}; redirects never wait.
    /// </summary>
    public int QueueBufferingMaxMessages { get; set; } = 200_000;

    /// <summary>
    /// Producer queue bound in KiB (librdkafka queue.buffering.max.kbytes). Hard memory cap per process for
    /// buffered clicks; whichever of the two bounds is reached first applies.
    /// </summary>
    public int QueueBufferingMaxKbytes { get; set; } = 65_536;

    /// <summary>Plaintext (local) | Ssl | SaslSsl (Amazon MSK with SCRAM).</summary>
    public string SecurityProtocol { get; set; } = "Plaintext";
    public string? SaslMechanism { get; set; }   // ScramSha512 for MSK
    public string? SaslUsername { get; set; }
    public string? SaslPassword { get; set; }    // from AWS Secrets Manager via ECS secrets, never in config files

    /// <summary>Measured: 5,000 events / 1 s gave +43 % drain throughput over 1,000 / 250 ms for Zipf-like traffic.</summary>
    public int BatchSize { get; set; } = 5000;
    public int BatchWindowMs { get; set; } = 1000;
}
