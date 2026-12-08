using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Application.Links;
using UrlShortener.Domain.Accounts;

namespace UrlShortener.Application.Analytics;

public enum StatsGranularity
{
    Day,
    Hour,
}

public sealed record Bucket(string Key, long Clicks);

public sealed record SeriesPoint(DateTimeOffset Start, long Clicks);

public sealed record LinkStats(
    string ShortCode,
    DateOnly From,
    DateOnly To,
    StatsGranularity Granularity,
    long TotalClicks,
    long UniqueClicks,
    IReadOnlyList<Bucket> ByCountry,
    IReadOnlyList<Bucket> ByDevice,
    IReadOnlyList<Bucket> ByReferrer,
    IReadOnlyList<SeriesPoint> Series,
    DateTimeOffset? DataThrough);

public sealed record StatsQuery(string Code, DateOnly? From, DateOnly? To, StatsGranularity Granularity);

/// <summary>
/// Stats are owner-only (or admin). Ranges are whole UTC days, bounded by MaxStatsRangeDays (and
/// MaxHourlyRangeDays for hourly series) so a single request has bounded cost.
/// </summary>
public sealed class StatsQueryHandler(ILinkStore store, IStatsReader reader, IOptions<AnalyticsOptions> options, TimeProvider time)
{
    public async Task<Result<LinkStats>> HandleAsync(StatsQuery q, Caller caller, CancellationToken ct)
    {
        var o = options.Value;
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var to = q.To ?? today;
        var from = q.From ?? to.AddDays(-6);
        if (from > to)
        {
            return AppError.Validation("invalid_range", "from must be on or before to.");
        }

        var days = to.DayNumber - from.DayNumber + 1;
        if (days > o.MaxStatsRangeDays)
        {
            return AppError.Validation("invalid_range", $"The range may span at most {o.MaxStatsRangeDays} days.");
        }

        if (q.Granularity == StatsGranularity.Hour && days > o.MaxHourlyRangeDays)
        {
            return AppError.Validation("invalid_range", $"Hourly granularity supports at most {o.MaxHourlyRangeDays} days.");
        }

        if (to > today.AddDays(1))
        {
            return AppError.Validation("invalid_range", "to must not be in the future.");
        }

        Domain.Links.LinkMapping? mapping;
        try
        {
            mapping = await store.GetAsync(q.Code, consistentRead: false, ct).ConfigureAwait(false);
        }
        catch (DataStoreUnavailableException)
        {
            return AppError.Unavailable("store_unavailable", "Temporarily unavailable.", TimeSpan.FromSeconds(5));
        }

        if (mapping is null)
        {
            return AppError.NotFound();
        }

        // Historical analytics remain available to the owner after disable/delete/archive.
        if (LinkLifecycleService.Authorize(mapping, caller) is { } denied)
        {
            return denied;
        }

        return await reader.ReadAsync(q.Code, from, to, q.Granularity, o.TopN, ct).ConfigureAwait(false);
    }
}
