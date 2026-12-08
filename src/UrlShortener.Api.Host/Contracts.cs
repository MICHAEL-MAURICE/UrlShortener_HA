using UrlShortener.Application.Analytics;
using UrlShortener.Domain.Links;

namespace UrlShortener.Api.Host;

/// <summary>POST /api/v1/shorten body. Use either expires_at (UTC instant) or expires_in_seconds, not both.</summary>
public sealed record ShortenRequest(string? LongUrl, string? CustomAlias, DateTimeOffset? ExpiresAt, long? ExpiresInSeconds);

public sealed record ShortenResponse(string ShortCode, string ShortUrl, string LongUrl, DateTime CreatedAt, DateTime? ExpiresAt, bool IsCustom);

public sealed record LinkResponse(string ShortCode, string ShortUrl, string? LongUrl, DateTime CreatedAt, DateTime? ExpiresAt,
    bool IsCustom, bool IsActive, string Status, string? StatusReason, string? UserId)
{
    public static LinkResponse From(LinkMapping m, string baseUrl) => new(m.ShortCode, BuildShortUrl(baseUrl, m.ShortCode), m.LongUrl,
        m.CreatedAt.UtcDateTime, m.ExpiresAt?.UtcDateTime, m.IsCustom, m.IsActive, m.Status.ToString().ToLowerInvariant(), m.StatusReason, m.UserId);

    public static string BuildShortUrl(string baseUrl, string code) => $"{baseUrl.TrimEnd('/')}/{code}";
}

public sealed record DisableRequest(string? Reason);

public sealed record AbuseReportRequest(string? Reason, string? Details);

public sealed record AbuseReportAccepted(long ReportId, string Status);

public sealed record AbuseReportItem(long Id, string ShortCode, string Reason, string? Details, DateTime CreatedAt, string Status);

public sealed record StatsResponse(
    string ShortCode,
    DateOnly From,
    DateOnly To,
    string Granularity,
    long TotalClicks,
    long UniqueClicks,
    string UniqueClicksMethod,
    IReadOnlyList<Bucket> ByCountry,
    IReadOnlyList<Bucket> ByDevice,
    IReadOnlyList<Bucket> ByReferrer,
    IReadOnlyList<SeriesPoint> Timeseries,
    StatsFreshness Freshness);

public sealed record StatsFreshness(DateTime GeneratedAt, DateTime? DataThrough, double? LagSeconds, string Target);
