using UrlShortener.Application.Analytics;
using UrlShortener.Application.Redirects;
using UrlShortener.Domain.Analytics;
using UrlShortener.Domain.Links;

namespace UrlShortener.Application.Abstractions;

// Ports exist only where there is a real second implementation (production adapter + test fake,
// or two production adapters such as CloudFront vs. the local edge emulator).

public enum ReserveOutcome
{
    Reserved,
    CodeTaken, // conditional insert lost: the key is owned (alias, generated code or tombstone)
}

/// <summary>Authoritative NoSQL mapping store (DynamoDB in production and locally).</summary>
public interface ILinkStore
{
    /// <exception cref="Common.DataStoreUnavailableException">on any infrastructure failure.</exception>
    Task<LinkMapping?> GetAsync(string code, bool consistentRead, CancellationToken ct);

    /// <summary>Atomic conditional insert shared by generated codes and aliases.</summary>
    Task<ReserveOutcome> TryReserveAsync(LinkMapping mapping, CancellationToken ct);

    /// <summary>Conditional (optimistic) status change. Returns null when <paramref name="expectedVersion"/> is stale.</summary>
    Task<LinkMapping?> TransitionAsync(string code, LinkStatus to, string? reason, long expectedVersion,
        DateTimeOffset now, bool clearLongUrl, CancellationToken ct);
}

public sealed record WriteLeaseState(bool HeldByThisRegion, string HolderRegion, long Epoch);

/// <summary>
/// Primary-write-region lease used for fenced failover. Implementations must fail closed: if the
/// lease cannot be confirmed within the configured staleness bound, report it as not held.
/// </summary>
public interface IWriteLease
{
    ValueTask<WriteLeaseState> GetAsync(CancellationToken ct);
}

public interface IIdAllocator
{
    /// <exception cref="Common.IdAllocationUnavailableException"/>
    ValueTask<ulong> NextAsync(CancellationToken ct);
}

/// <summary>Regional shared cache (Redis).</summary>
public interface ILinkCache
{
    /// <returns>null on a cache miss.</returns>
    /// <exception cref="Common.CacheUnavailableException">on timeout/error/open circuit.</exception>
    ValueTask<CachedLink?> GetAsync(string code);

    /// <summary>Version-fenced fill: writes only if no entry with a higher version exists.</summary>
    ValueTask SetIfNotOlderAsync(CachedLink entry, TimeSpan ttl);
}

public sealed record LinkInvalidation(string Code, long Version, CachedState State);

/// <summary>Fan-out to every redirect instance's in-process cache.</summary>
public interface IInvalidationPublisher
{
    Task PublishAsync(LinkInvalidation invalidation);
}

/// <summary>Edge/CDN purge. Non-blocking: implementations retry in the background within the edge TTL bound.</summary>
public interface IEdgeCachePurger
{
    void RequestPurge(string code);
}

public interface IClickPublisher
{
    /// <summary>Non-blocking. Returns false when the bounded buffer is full (event dropped and counted).</summary>
    bool TryPublish(ClickEvent click);

    double FillRatio { get; }
}

public sealed record RateLimitDecision(bool Allowed, int Limit, int Remaining, TimeSpan? RetryAfter);

public interface IRateLimiter
{
    ValueTask<RateLimitDecision> AcquireAsync(string bucket, int limit, TimeSpan window, CancellationToken ct);
}

public interface IBlockedDomainProvider
{
    ValueTask<IReadOnlySet<string>> GetAsync(CancellationToken ct);
}

/// <summary>SQL ownership/lifecycle index (listing, archival scans). The mapping item stays authoritative.</summary>
public interface ILinkIndex
{
    Task RecordCreatedAsync(LinkMapping mapping, CancellationToken ct);
    Task RecordStatusAsync(string code, LinkStatus status, DateTimeOffset at, CancellationToken ct);
    Task<IReadOnlyList<string>> FindArchiveCandidatesAsync(DateTimeOffset inactiveBefore, int limit, CancellationToken ct);
}

/// <summary>Cold storage for archived mappings (S3 in production, a SQL table locally).</summary>
public interface ILinkArchive
{
    Task StoreAsync(LinkMapping mapping, DateTimeOffset archivedAt, CancellationToken ct);
}

public sealed record AbuseReport(string ShortCode, string Reason, string? Details, string? ReporterUserId, string ReporterIpHash, DateTimeOffset CreatedAt, long Id = 0, string Status = "open");

public interface IAbuseReportStore
{
    Task<long> AddAsync(AbuseReport report, CancellationToken ct);
    Task<IReadOnlyList<AbuseReport>> ListOpenAsync(int limit, CancellationToken ct);
    Task ResolveForCodeAsync(string code, string resolution, CancellationToken ct);
}

public interface IStatsReader
{
    Task<LinkStats> ReadAsync(string code, DateOnly from, DateOnly to, StatsGranularity granularity, int topN, CancellationToken ct);
}

public sealed record SinkResult(int Inserted, int Duplicates);

/// <summary>Reporting store writer. Must be idempotent on EventId (replay and duplicate delivery).</summary>
public interface IClickSink
{
    Task<SinkResult> StoreAsync(IReadOnlyList<EnrichedClick> batch, CancellationToken ct);
}

public interface ICountryResolver
{
    string? Resolve(string? ipPrefix);
}
