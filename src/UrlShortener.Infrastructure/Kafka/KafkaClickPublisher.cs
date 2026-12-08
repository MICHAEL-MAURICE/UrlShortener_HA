using System.Threading.Channels;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Analytics;

namespace UrlShortener.Infrastructure.Kafka;

/// <summary>
/// Asynchronous click publishing with an explicit overflow policy:
///  * The redirect thread only does a non-blocking TryWrite into a bounded in-memory channel.
///  * Full buffer → the event is dropped and counted (urlshortener.clicks.dropped{reason=buffer_full}).
///    Redirects never wait on analytics.
///  * Above Analytics:DegradeAtFillRatio, callers publish reduced-detail events (no UA/referrer).
///  * A single background loop hands events to librdkafka (idempotent producer, acks=all, lz4, 5 ms linger).
///    Delivery failures after MessageTimeoutMs (default 5 min) are counted as dropped{reason=delivery_failed};
///    while the broker is unreachable, librdkafka holds clicks up to QueueBufferingMaxMessages / MaxKbytes, beyond
///    which new clicks are dropped as {reason=producer_queue_full}.
/// Partition key: see KafkaOptions.KeySpread (short code spread over a few partitions — locality for aggregation
/// without confining a viral link to one partition).
/// Delivery semantics: at-most-once on process crash (buffered events are lost), at-least-once
/// across broker retries; consumers dedupe by event_id.
/// </summary>
public sealed class KafkaClickPublisher : BackgroundService, IClickPublisher
{
    private readonly Channel<ClickEvent> _channel;
    private readonly int _capacity;
    private readonly KafkaOptions _kafka;
    private readonly AppMetrics _metrics;
    private readonly ILogger<KafkaClickPublisher> _logger;

    public KafkaClickPublisher(IOptions<KafkaOptions> kafka, IOptions<AnalyticsOptions> analytics, AppMetrics metrics, ILogger<KafkaClickPublisher> logger)
    {
        _kafka = kafka.Value;
        _capacity = Math.Max(1, analytics.Value.BufferCapacity);
        _metrics = metrics;
        _logger = logger;
        _channel = Channel.CreateBounded<ClickEvent>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // TryWrite returns false when full; nothing ever waits
            SingleReader = true,
            SingleWriter = false,
        });
        metrics.Meter.CreateObservableGauge("urlshortener.clicks.buffer_depth", () => _channel.Reader.Count);
    }

    public double FillRatio => (double)_channel.Reader.Count / _capacity;

    public bool TryPublish(ClickEvent click)
    {
        if (_channel.Writer.TryWrite(click))
        {
            if (click.Degraded)
            {
                _metrics.ClicksDegraded.Add(1);
            }

            return true;
        }

        _metrics.ClicksDropped.Add(1, DroppedBufferFull);
        return false;
    }

    private static readonly KeyValuePair<string, object?> DroppedBufferFull = new("reason", "buffer_full");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var producer = new ProducerBuilder<string, byte[]>(_kafka.Secure(new ProducerConfig
        {
            BootstrapServers = _kafka.BootstrapServers,
            ClientId = _kafka.ClientId,
            Acks = Acks.All,
            EnableIdempotence = true,
            LingerMs = 5,
            CompressionType = CompressionType.Lz4,
            MessageTimeoutMs = _kafka.MessageTimeoutMs,
            QueueBufferingMaxMessages = _kafka.QueueBufferingMaxMessages,
            QueueBufferingMaxKbytes = _kafka.QueueBufferingMaxKbytes,
        })).SetErrorHandler((_, e) => _logger.LogWarning("Kafka producer error: {Reason}", e.Reason)).Build();

        try
        {
            await foreach (var click in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                Produce(producer, click);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            // Drain what is left on shutdown (bounded by the flush timeout).
            while (_channel.Reader.TryRead(out var click))
            {
                Produce(producer, click);
            }

            producer.Flush(TimeSpan.FromSeconds(5));
        }
    }

    private void Produce(IProducer<string, byte[]> producer, ClickEvent click)
    {
        try
        {
            producer.Produce(_kafka.ClickTopic, new Message<string, byte[]> { Key = KafkaOptions.PartitionKey(_kafka.KeySpread, click.ShortCode, click.EventId), Value = ClickEventSerializer.Serialize(click) }, report =>
            {
                if (report.Error.IsError)
                {
                    _metrics.ClicksDropped.Add(1, new KeyValuePair<string, object?>("reason", "delivery_failed"));
                }
                else
                {
                    _metrics.ClicksPublished.Add(1);
                }
            });
        }
        catch (ProduceException<string, byte[]>)
        {
            _metrics.ClicksDropped.Add(1, new KeyValuePair<string, object?>("reason", "producer_queue_full"));
        }
    }
}
