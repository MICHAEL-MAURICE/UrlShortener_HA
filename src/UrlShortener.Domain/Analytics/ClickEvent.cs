namespace UrlShortener.Domain.Analytics;

/// <summary>
/// Minimal click record captured by whichever layer served the redirect (edge or origin).
/// Privacy: the full client IP never leaves the capture layer. Only a truncated prefix (/24 IPv4,
/// /48 IPv6, used for coarse geo when the edge did not supply a country) and a keyed visitor hash
/// (used only for unique-click estimation) are published.
/// </summary>
public sealed record ClickEvent(
    string EventId,
    string ShortCode,
    DateTimeOffset OccurredAt,
    string Source,        // "edge" | "origin"
    string CacheStatus,   // "hit" | "miss" | "origin"
    string? IpPrefix,
    ulong VisitorHash,
    string? UserAgent,
    string? Referrer,
    string? Country,      // ISO-3166 alpha-2 from a trusted edge header, if any
    bool Degraded);       // true when detail was shed under overload

/// <summary>Click after worker enrichment; this is what the reporting store persists.</summary>
public sealed record EnrichedClick(
    string EventId,
    string ShortCode,
    DateTimeOffset OccurredAt,
    string Country,
    string Device,
    string Referrer,
    ulong VisitorHash,
    string Source);
