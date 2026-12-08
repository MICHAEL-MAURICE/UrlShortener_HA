using LinkOptions = UrlShortener.Application.Common.LinkOptions;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Abuse;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Application.Links;
using UrlShortener.ServiceDefaults;

namespace UrlShortener.Api.Host;

public static class ApiEndpoints
{
    public static void MapApiEndpoints(this WebApplication app)
    {
        var v1 = app.MapGroup("/api/v1");

        v1.MapPost("/shorten", ShortenAsync)
            .WithName("Shorten").WithSummary("Create a short link")
            .Produces<ShortenResponse>(StatusCodes.Status201Created)
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409).ProducesProblem(429).ProducesProblem(503);

        v1.MapGet("/links/{shortCode}", GetLinkAsync)
            .WithName("GetLink").WithSummary("Get link details (owner or admin)")
            .Produces<LinkResponse>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);

        v1.MapPost("/links/{shortCode}/disable", DisableAsync)
            .WithName("DisableLink").WithSummary("Disable a link (owner or admin). Terminal: the code is never reissued.")
            .Produces<LinkResponse>().ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409);

        v1.MapDelete("/links/{shortCode}", DeleteAsync)
            .WithName("DeleteLink").WithSummary("Soft-delete a link (owner or admin). Historical analytics are kept.")
            .Produces(StatusCodes.Status204NoContent).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);

        v1.MapPost("/links/{shortCode}/report", ReportAsync)
            .WithName("ReportAbuse").WithSummary("Report an abusive link (anyone; rate limited per IP)")
            .Produces<AbuseReportAccepted>(StatusCodes.Status202Accepted).ProducesProblem(400).ProducesProblem(404).ProducesProblem(429);

        v1.MapGet("/stats/{shortCode}", StatsAsync)
            .WithName("GetStats").WithSummary("Click analytics (owner or admin). Whole UTC days, bounded range.")
            .Produces<StatsResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(404);

        v1.MapGet("/admin/abuse-reports", AbuseQueueAsync)
            .WithName("ListAbuseReports").WithSummary("Open abuse reports (admin)")
            .Produces<IReadOnlyList<AbuseReportItem>>().ProducesProblem(401).ProducesProblem(403);
    }

    private static async Task<IResult> ShortenAsync(ShortenRequest? body, HttpContext ctx, CallerResolver callers,
        CreateLinkHandler handler, IOptions<LinkOptions> links)
    {
        if (body is null)
        {
            return ErrorResults.Problem(AppError.Validation("malformed_request", "A JSON body is required."), ctx);
        }

        var caller = await callers.ResolveAsync(ctx);
        if (!caller.IsSuccess)
        {
            return ErrorResults.Problem(caller.Error!, ctx);
        }

        var result = await handler.HandleAsync(new CreateLinkCommand(body.LongUrl, body.CustomAlias, body.ExpiresAt, body.ExpiresInSeconds),
            caller.Value!, ctx.RequestAborted);
        if (!result.IsSuccess)
        {
            return ErrorResults.Problem(result.Error!, ctx);
        }

        var m = result.Value!;
        var shortUrl = LinkResponse.BuildShortUrl(links.Value.PublicBaseUrl, m.ShortCode);
        return Results.Created(shortUrl, new ShortenResponse(m.ShortCode, shortUrl, m.LongUrl!, m.CreatedAt.UtcDateTime, m.ExpiresAt?.UtcDateTime, m.IsCustom));
    }

    private static async Task<IResult> GetLinkAsync(string shortCode, HttpContext ctx, CallerResolver callers, LinkLifecycleService lifecycle,
        IOptions<LinkOptions> links)
    {
        var caller = await callers.ResolveAsync(ctx);
        if (!caller.IsSuccess)
        {
            return ErrorResults.Problem(caller.Error!, ctx);
        }

        var result = await lifecycle.GetAsync(shortCode, caller.Value!, ctx.RequestAborted);
        return result.IsSuccess ? Results.Ok(LinkResponse.From(result.Value!, links.Value.PublicBaseUrl)) : ErrorResults.Problem(result.Error!, ctx);
    }

    private static async Task<IResult> DisableAsync(string shortCode, DisableRequest? body, HttpContext ctx, CallerResolver callers,
        LinkLifecycleService lifecycle, IAbuseReportStore reports, IOptions<LinkOptions> links)
    {
        var caller = await callers.ResolveAsync(ctx);
        if (!caller.IsSuccess)
        {
            return ErrorResults.Problem(caller.Error!, ctx);
        }

        if (body?.Reason is { Length: > 200 })
        {
            return ErrorResults.Problem(AppError.Validation("invalid_reason", "reason must be at most 200 characters."), ctx);
        }

        var result = await lifecycle.DisableAsync(shortCode, caller.Value!, body?.Reason, ctx.RequestAborted);
        if (!result.IsSuccess)
        {
            return ErrorResults.Problem(result.Error!, ctx);
        }

        if (caller.Value!.IsAdmin)
        {
            await reports.ResolveForCodeAsync(shortCode, "link_disabled", ctx.RequestAborted);
        }

        return Results.Ok(LinkResponse.From(result.Value!, links.Value.PublicBaseUrl));
    }

    private static async Task<IResult> DeleteAsync(string shortCode, HttpContext ctx, CallerResolver callers, LinkLifecycleService lifecycle)
    {
        var caller = await callers.ResolveAsync(ctx);
        if (!caller.IsSuccess)
        {
            return ErrorResults.Problem(caller.Error!, ctx);
        }

        var result = await lifecycle.DeleteAsync(shortCode, caller.Value!, ctx.RequestAborted);
        return result.IsSuccess ? Results.NoContent() : ErrorResults.Problem(result.Error!, ctx);
    }

    private static async Task<IResult> ReportAsync(string shortCode, AbuseReportRequest? body, HttpContext ctx, CallerResolver callers,
        AbuseReportHandler handler)
    {
        var caller = await callers.ResolveAsync(ctx);
        if (!caller.IsSuccess)
        {
            return ErrorResults.Problem(caller.Error!, ctx);
        }

        var result = await handler.ReportAsync(shortCode, new AbuseReportCommand(body?.Reason, body?.Details), caller.Value!, ctx.RequestAborted);
        return result.IsSuccess
            ? Results.Accepted(value: new AbuseReportAccepted(result.Value, "open"))
            : ErrorResults.Problem(result.Error!, ctx);
    }

    private static async Task<IResult> StatsAsync(string shortCode, DateOnly? from, DateOnly? to, string? granularity, HttpContext ctx,
        CallerResolver callers, StatsQueryHandler handler, TimeProvider time)
    {
        var caller = await callers.ResolveAsync(ctx);
        if (!caller.IsSuccess)
        {
            return ErrorResults.Problem(caller.Error!, ctx);
        }

        StatsGranularity g;
        switch (granularity?.ToLowerInvariant())
        {
            case null or "" or "day": g = StatsGranularity.Day; break;
            case "hour": g = StatsGranularity.Hour; break;
            default: return ErrorResults.Problem(AppError.Validation("invalid_granularity", "granularity must be 'day' or 'hour'."), ctx);
        }

        var result = await handler.HandleAsync(new StatsQuery(shortCode, from, to, g), caller.Value!, ctx.RequestAborted);
        if (!result.IsSuccess)
        {
            return ErrorResults.Problem(result.Error!, ctx);
        }

        var s = result.Value!;
        var now = time.GetUtcNow();
        return Results.Ok(new StatsResponse(
            s.ShortCode, s.From, s.To, g.ToString().ToLowerInvariant(), s.TotalClicks, s.UniqueClicks,
            "hyperloglog_p12_daily_merge (~1.6% std error); visitor = keyed hash of client IP + user agent",
            s.ByCountry, s.ByDevice, s.ByReferrer, s.Series,
            new StatsFreshness(now.UtcDateTime, s.DataThrough?.UtcDateTime,
                s.DataThrough is { } d ? Math.Max(0, Math.Round((now - d).TotalSeconds, 1)) : null,
                "p95 freshness < 60 s under nominal load")));
    }

    private static async Task<IResult> AbuseQueueAsync(int? limit, HttpContext ctx, CallerResolver callers, IAbuseReportStore reports)
    {
        var caller = await callers.ResolveAsync(ctx);
        if (!caller.IsSuccess)
        {
            return ErrorResults.Problem(caller.Error!, ctx);
        }

        if (!caller.Value!.IsAdmin)
        {
            return ErrorResults.Problem(caller.Value.IsAuthenticated ? AppError.Forbidden("Administrators only.") : AppError.Unauthenticated("API key required."), ctx);
        }

        var items = await reports.ListOpenAsync(Math.Clamp(limit ?? 100, 1, 500), ctx.RequestAborted);
        return Results.Ok(items.Select(r => new AbuseReportItem(r.Id, r.ShortCode, r.Reason, r.Details, r.CreatedAt.UtcDateTime, r.Status)));
    }
}
