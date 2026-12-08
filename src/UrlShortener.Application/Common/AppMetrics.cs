using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace UrlShortener.Application.Common;

/// <summary>
/// All custom instruments live on one Meter ("UrlShortener"). Tags are low-cardinality by design:
/// never a short code, URL, IP or user id.
/// </summary>
public sealed class AppMetrics
{
    public const string MeterName = "UrlShortener";
    public static readonly ActivitySource ActivitySource = new("UrlShortener");

    public AppMetrics(IMeterFactory factory)
    {
        Meter = factory.Create(MeterName);
        RedirectRequests = Meter.CreateCounter<long>("urlshortener.redirect.requests", description: "Redirect requests by outcome and serving layer");
        RedirectDuration = Meter.CreateHistogram<double>("urlshortener.redirect.duration", "ms", "Server-side redirect resolution time",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.25, 0.5, 1, 2, 5, 10, 25, 50, 100, 250, 500, 1000] });
        CacheLookups = Meter.CreateCounter<long>("urlshortener.cache.lookups", description: "Cache lookups by layer and result");
        CoalescedLookups = Meter.CreateCounter<long>("urlshortener.cache.coalesced", description: "Lookups that joined an in-flight fill");
        DataStoreDuration = Meter.CreateHistogram<double>("urlshortener.datastore.duration", "ms", "Mapping store latency by operation",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 2, 5, 10, 25, 50, 100, 250, 500, 1000] });
        BulkheadRejections = Meter.CreateCounter<long>("urlshortener.datastore.bulkhead_rejections", description: "Store reads shed by backpressure");
        LinksCreated = Meter.CreateCounter<long>("urlshortener.links.created");
        AliasConflicts = Meter.CreateCounter<long>("urlshortener.links.alias_conflicts");
        CodeCollisions = Meter.CreateCounter<long>("urlshortener.links.code_collisions", description: "Generated code already owned; advanced and retried");
        ReservedSkips = Meter.CreateCounter<long>("urlshortener.links.reserved_skips");
        LinksRetired = Meter.CreateCounter<long>("urlshortener.links.retired");
        QuotaRejections = Meter.CreateCounter<long>("urlshortener.quota.rejections");
        AbuseBlocks = Meter.CreateCounter<long>("urlshortener.abuse.blocks");
        AbuseReports = Meter.CreateCounter<long>("urlshortener.abuse.reports");
        IndexFailures = Meter.CreateCounter<long>("urlshortener.links.index_failures", description: "SQL ownership index writes that failed (repaired by reconciliation)");
        ClicksPublished = Meter.CreateCounter<long>("urlshortener.clicks.published");
        ClicksDropped = Meter.CreateCounter<long>("urlshortener.clicks.dropped", description: "Click events lost at capture (buffer overflow or delivery failure)");
        ClicksDegraded = Meter.CreateCounter<long>("urlshortener.clicks.degraded", description: "Click events published with reduced detail");
        EventsProcessed = Meter.CreateCounter<long>("urlshortener.analytics.events");
        AnalyticsBatchDuration = Meter.CreateHistogram<double>("urlshortener.analytics.batch.duration", "ms");
        AnalyticsStageDuration = Meter.CreateHistogram<double>("urlshortener.analytics.stage.duration", "ms", "Reporting-store write time per stage of a batch",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.5, 1, 2, 5, 10, 25, 50, 100, 250, 500, 1000, 2500] });
        EdgePurges = Meter.CreateCounter<long>("urlshortener.edge.purges");
        EdgePurgeDelay = Meter.CreateHistogram<double>("urlshortener.edge.purge.delay", "ms", "Time from disable to confirmed edge purge");
        InvalidationsReceived = Meter.CreateCounter<long>("urlshortener.invalidations.received");
        HotKeyAdmissions = Meter.CreateCounter<long>("urlshortener.cache.hot_key_admissions");
    }

    public Meter Meter { get; }
    public Counter<long> RedirectRequests { get; }
    public Histogram<double> RedirectDuration { get; }
    public Counter<long> CacheLookups { get; }
    public Counter<long> CoalescedLookups { get; }
    public Histogram<double> DataStoreDuration { get; }
    public Counter<long> BulkheadRejections { get; }
    public Counter<long> LinksCreated { get; }
    public Counter<long> AliasConflicts { get; }
    public Counter<long> CodeCollisions { get; }
    public Counter<long> ReservedSkips { get; }
    public Counter<long> LinksRetired { get; }
    public Counter<long> QuotaRejections { get; }
    public Counter<long> AbuseBlocks { get; }
    public Counter<long> AbuseReports { get; }
    public Counter<long> IndexFailures { get; }
    public Counter<long> ClicksPublished { get; }
    public Counter<long> ClicksDropped { get; }
    public Counter<long> ClicksDegraded { get; }
    public Counter<long> EventsProcessed { get; }
    public Histogram<double> AnalyticsBatchDuration { get; }
    public Histogram<double> AnalyticsStageDuration { get; }
    public Counter<long> EdgePurges { get; }
    public Histogram<double> EdgePurgeDelay { get; }
    public Counter<long> InvalidationsReceived { get; }
    public Counter<long> HotKeyAdmissions { get; }
}
