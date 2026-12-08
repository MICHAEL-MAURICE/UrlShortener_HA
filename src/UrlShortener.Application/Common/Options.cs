namespace UrlShortener.Application.Common;

public sealed class LinkOptions
{
    public const string Section = "Links";

    /// <summary>Public base for short URLs, e.g. https://sho.rt. Its host is also blocked as a destination.</summary>
    public string PublicBaseUrl { get; set; } = "http://localhost:8080";

    /// <summary>Extra hostnames that must never be destinations (redirect loops).</summary>
    public string[] AdditionalOwnHosts { get; set; } = [];

    public TimeSpan DefaultExpiry { get; set; } = TimeSpan.FromDays(730);

    public TimeSpan MinExpiry { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan MaxExpiry { get; set; } = TimeSpan.FromDays(3650);

    /// <summary>Bounded retry when a generated code is already taken (by an alias) or reserved.</summary>
    public int MaxGeneratedCodeAttempts { get; set; } = 5;
}

public sealed class CacheOptions
{
    public const string Section = "Cache";

    /// <summary>Also the worst-case cross-region stale window if the stream invalidator is down (alerted).</summary>
    public TimeSpan RedisPositiveTtl { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan RedisNegativeTtl { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan RedisInactiveTtl { get; set; } = TimeSpan.FromHours(24);
    public double TtlJitterRatio { get; set; } = 0.1;

    public bool LocalEnabled { get; set; } = true;

    /// <summary>Regional Redis cache on the redirect read path. Disable only for experiments (every miss of L1 hits the store).</summary>
    public bool RedisEnabled { get; set; } = true;
    public TimeSpan LocalTtl { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan LocalNegativeTtl { get; set; } = TimeSpan.FromSeconds(1);
    public int LocalMaxEntries { get; set; } = 100_000;
    public int HotKeyThreshold { get; set; } = 3;
    public TimeSpan HotKeyWindow { get; set; } = TimeSpan.FromSeconds(1);
    public int HotKeyTrackerMaxKeys { get; set; } = 200_000;

    /// <summary>Re-read with ConsistentRead before declaring an authoritative miss (read-after-create safety).</summary>
    public bool ConsistentReadOnMiss { get; set; } = true;

    /// <summary>Datastore backpressure during cache bypass: max concurrent reads per instance.</summary>
    public int DataStoreMaxConcurrency { get; set; } = 128;

    /// <summary>How long a request may wait for a datastore slot before failing with 503.</summary>
    public TimeSpan DataStoreQueueTimeout { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Total budget for one coalesced cache+store lookup.</summary>
    public TimeSpan LookupBudget { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>Upper bound on shared (edge) caching of a 302. Also the maximum edge stale window after a disable.</summary>
    public TimeSpan EdgeMaxTtl { get; set; } = TimeSpan.FromSeconds(60);
}

public sealed class QuotaOptions
{
    public const string Section = "Quotas";

    public int AnonymousPerHour { get; set; } = 10;
    public int RegisteredPerHour { get; set; } = 100;
    public int PremiumPerHour { get; set; } = 10_000;
    public TimeSpan Window { get; set; } = TimeSpan.FromHours(1);
    public int AbuseReportsPerHourPerIp { get; set; } = 20;
}

public sealed class AnalyticsOptions
{
    public const string Section = "Analytics";

    /// <summary>HMAC key for visitor hashes. Rotating it resets unique-visitor continuity.</summary>
    public string VisitorHashKey { get; set; } = "change-me-local-only";

    /// <summary>When true, the origin does not emit clicks for requests that arrived via the trusted edge (the edge log is the capture point).</summary>
    public bool EdgeCapturesClicks { get; set; } = true;

    public int BufferCapacity { get; set; } = 50_000;

    /// <summary>Above this buffer fill ratio, user-agent and referrer are dropped from events (reduced detail).</summary>
    public double DegradeAtFillRatio { get; set; } = 0.8;

    public TimeSpan RawRetention { get; set; } = TimeSpan.FromDays(30);

    public int MaxStatsRangeDays { get; set; } = 90;
    public int MaxHourlyRangeDays { get; set; } = 7;
    public int TopN { get; set; } = 20;
}

public sealed class RegionOptions
{
    public const string Section = "Region";

    public string Name { get; set; } = "local-1";

    /// <summary>When false (single-region dev), the lease is always considered held.</summary>
    public bool WriteFencingEnabled { get; set; } = true;

    /// <summary>How long a confirmed lease answer is reused before re-reading it.</summary>
    public TimeSpan LeaseCacheTtl { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Fail closed: if the lease could not be re-confirmed for this long, stop accepting writes.</summary>
    public TimeSpan LeaseMaxStaleness { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A newly promoted region waits this long after the lease flip before writing. Must exceed LeaseMaxStaleness.</summary>
    public TimeSpan PromotionDelay { get; set; } = TimeSpan.FromSeconds(10);
}
