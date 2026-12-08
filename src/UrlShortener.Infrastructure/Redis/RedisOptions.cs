namespace UrlShortener.Infrastructure.Redis;

public sealed class RedisOptions
{
    public const string Section = "Redis";

    public string ConnectionString { get; set; } = "localhost:6379";
    public string KeyPrefix { get; set; } = "us:";

    /// <summary>Per-operation timeout on the redirect path.</summary>
    public int OperationTimeoutMs { get; set; } = 50;

    public double BreakerFailureRatio { get; set; } = 0.5;
    public int BreakerMinimumThroughput { get; set; } = 10;
    public int BreakerBreakSeconds { get; set; } = 5;

    /// <summary>Rate-limiter calls (write path) get their own timeout and breaker, so API pressure cannot trip the redirect cache breaker.</summary>
    public int RateLimiterTimeoutMs { get; set; } = 250;
}
