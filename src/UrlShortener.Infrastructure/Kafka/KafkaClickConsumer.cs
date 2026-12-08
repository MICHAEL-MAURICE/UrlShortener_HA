using System.Diagnostics.Metrics;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Analytics;
using UrlShortener.Infrastructure.Postgres;

namespace UrlShortener.Infrastructure.Kafka;

/// <summary>
/// Analytics consumer: poll a batch (≤ BatchSize or BatchWindowMs) → process idempotently → commit
/// offsets. A failed batch is retried with backoff without committing; on restart the batch is
/// redelivered and deduplicated by event_id. Malformed messages are skipped and counted (poison).
/// Exposes consumer lag (messages) per process as a gauge.
/// </summary>
public sealed class KafkaClickConsumer(
    IServiceProvider services,
    IOptions<KafkaOptions> options,
    PgAnalyticsMaintenance maintenance,
    AppMetrics metrics,
    TimeProvider time,
    ILogger<KafkaClickConsumer> logger) : BackgroundService
{
    private long _lag;
    private int _consecutiveFailures;

    public long Lag => Interlocked.Read(ref _lag);

    public bool Healthy => _consecutiveFailures < 5;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => Run(stoppingToken), stoppingToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task Run(CancellationToken ct)
    {
        var o = options.Value;
        if (!o.ConsumerEnabled)
        {
            logger.LogInformation("Analytics consumer disabled in this region (Kafka:ConsumerEnabled=false)");
            return;
        }

        metrics.Meter.CreateObservableGauge("urlshortener.analytics.consumer_lag", () => Lag, description: "Unprocessed click events (messages)");
        var processor = services.GetRequiredService<ClickProcessor>();
        using var consumer = new ConsumerBuilder<string, byte[]>(o.Secure(new ConsumerConfig
        {
            BootstrapServers = o.BootstrapServers,
            GroupId = o.ConsumerGroup,
            ClientId = o.ClientId,
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            MaxPollIntervalMs = 60_000,   // also the rebalance timeout: bounds how long a dead member can stall the group
            SessionTimeoutMs = 10_000,
            HeartbeatIntervalMs = 3_000,
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
        })).SetErrorHandler((_, e) => logger.LogWarning("Kafka consumer error: {Reason}", e.Reason)).Build();
        consumer.Subscribe(string.IsNullOrEmpty(o.SubscribePattern) ? o.ClickTopic : o.SubscribePattern);

        var lastWatermark = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            var batch = new List<ConsumeResult<string, byte[]>>(o.BatchSize);
            var deadline = DateTime.UtcNow.AddMilliseconds(o.BatchWindowMs);
            try
            {
                while (batch.Count < o.BatchSize)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    var r = consumer.Consume(remaining);
                    if (r is null)
                    {
                        break;
                    }

                    batch.Add(r);
                }
            }
            catch (ConsumeException ex)
            {
                logger.LogWarning("Consume failed: {Reason}", ex.Error.Reason);
                await Task.Delay(1000, ct).ConfigureAwait(false);
                continue;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            UpdateLag(consumer);

            if (batch.Count > 0)
            {
                var events = new List<ClickEvent>(batch.Count);
                foreach (var r in batch)
                {
                    if (ClickEventSerializer.TryDeserialize(r.Message.Value) is { } e)
                    {
                        events.Add(e);
                    }
                    else
                    {
                        metrics.EventsProcessed.Add(1, new KeyValuePair<string, object?>("result", "poison"));
                    }
                }

                if (!await ProcessWithRetryAsync(processor, events, ct).ConfigureAwait(false))
                {
                    break; // shutting down; uncommitted batch will be redelivered
                }

                consumer.Commit(batch.GroupBy(r => r.TopicPartition)
                    .Select(g => new TopicPartitionOffset(g.Key, g.Max(r => r.Offset.Value) + 1)));
                UpdateLag(consumer);
            }

            // Freshness watermark: "everything that happened before X is in the reporting store".
            var now = time.GetUtcNow();
            if (now - lastWatermark > TimeSpan.FromSeconds(2))
            {
                var through = Lag == 0 ? now : batch.Count > 0 ? batch.Min(r => r.Message.Timestamp.UtcDateTime) : (DateTimeOffset?)null;
                if (through is { } t)
                {
                    try
                    {
                        await maintenance.UpdateWatermarkAsync($"{o.ClickTopic}/{o.ConsumerGroup}", t, ct).ConfigureAwait(false);
                        lastWatermark = now;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogDebug(ex, "Watermark update failed");
                    }
                }
            }
        }

        try
        {
            consumer.Close();
        }
        catch (KafkaException)
        {
        }
    }

    private async Task<bool> ProcessWithRetryAsync(ClickProcessor processor, List<ClickEvent> events, CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(500);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await processor.ProcessAsync(events, ct).ConfigureAwait(false);
                _consecutiveFailures = 0;
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _consecutiveFailures++;
                logger.LogError(ex, "Click batch failed; retrying in {Delay}", delay);
                await Task.Delay(delay, ct).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 30_000));
            }
        }

        return false;
    }

    private DateTime _lagCheckedAt = DateTime.MinValue;
    private readonly Dictionary<TopicPartition, Offset> _committed = new();

    /// <summary>
    /// Lag = high watermark − position. Uses the client's cached watermarks (no broker round trip) and is
    /// throttled to once per 5 s so it never sits on the processing path. Falls back to a broker query only
    /// when the cache has no value yet (right after assignment).
    /// </summary>
    private void UpdateLag(IConsumer<string, byte[]> consumer, bool force = false)
    {
        if (!force && DateTime.UtcNow - _lagCheckedAt < TimeSpan.FromSeconds(5))
        {
            return;
        }

        _lagCheckedAt = DateTime.UtcNow;
        try
        {
            var assignment = consumer.Assignment;
            if (assignment.Count == 0)
            {
                Interlocked.Exchange(ref _lag, -1); // unknown until partitions are assigned
                return;
            }

            long lag = 0;
            foreach (var tp in assignment)
            {
                var w = consumer.GetWatermarkOffsets(tp);
                if (w.High == Offset.Unset)
                {
                    w = consumer.QueryWatermarkOffsets(tp, TimeSpan.FromMilliseconds(500));
                }

                var pos = consumer.Position(tp);
                if (pos == Offset.Unset)
                {
                    if (!_committed.TryGetValue(tp, out pos))
                    {
                        pos = consumer.Committed([tp], TimeSpan.FromMilliseconds(500)).FirstOrDefault()?.Offset ?? Offset.Unset;
                        _committed[tp] = pos;
                    }

                    if (pos == Offset.Unset)
                    {
                        pos = w.Low;
                    }
                }

                lag += Math.Max(0, w.High.Value - pos.Value);
            }

            Interlocked.Exchange(ref _lag, lag);
        }
        catch (KafkaException ex)
        {
            logger.LogDebug("Lag query failed: {Reason}", ex.Error.Reason);
        }
    }
}
