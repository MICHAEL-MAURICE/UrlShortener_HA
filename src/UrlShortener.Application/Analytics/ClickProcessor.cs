using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Analytics;

namespace UrlShortener.Application.Analytics;

public sealed record BatchOutcome(int Received, int Inserted, int Duplicates, int Late);

/// <summary>
/// Worker use case: filter late events, enrich, and hand an idempotent batch to the reporting store.
/// Events older than the raw retention window are dropped (and counted) because their dedupe keys may
/// already have been purged; re-ingesting them could double count.
/// </summary>
public sealed class ClickProcessor(IClickSink sink, ClickEnricher enricher, IOptions<AnalyticsOptions> options,
    TimeProvider time, AppMetrics metrics, ILogger<ClickProcessor> logger)
{
    private static readonly TimeSpan SafetyMargin = TimeSpan.FromHours(1);

    public async Task<BatchOutcome> ProcessAsync(IReadOnlyList<ClickEvent> events, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var cutoff = time.GetUtcNow() - options.Value.RawRetention + SafetyMargin;
        var late = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<EnrichedClick>(events.Count);
        foreach (var e in events)
        {
            if (e.OccurredAt < cutoff)
            {
                late++;
                continue;
            }

            if (seen.Add(e.EventId))
            {
                batch.Add(enricher.Enrich(e));
            }
        }

        var result = batch.Count == 0 ? new SinkResult(0, 0) : await sink.StoreAsync(batch, ct).ConfigureAwait(false);
        var duplicates = result.Duplicates + (events.Count - late - batch.Count);
        metrics.EventsProcessed.Add(result.Inserted, new KeyValuePair<string, object?>("result", "inserted"));
        metrics.EventsProcessed.Add(duplicates, new KeyValuePair<string, object?>("result", "duplicate"));
        metrics.EventsProcessed.Add(late, new KeyValuePair<string, object?>("result", "late_dropped"));
        metrics.AnalyticsBatchDuration.Record(sw.Elapsed.TotalMilliseconds);
        if (late > 0)
        {
            logger.LogWarning("Dropped {Late} click events older than the raw retention window", late);
        }

        return new BatchOutcome(events.Count, result.Inserted, duplicates, late);
    }
}
