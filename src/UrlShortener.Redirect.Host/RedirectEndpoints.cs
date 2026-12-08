using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Application.Redirects;
using UrlShortener.Infrastructure.Edge;

namespace UrlShortener.Redirect.Host;

public static class RedirectEndpoints
{
    private static readonly byte[] NotFoundBody = Encoding.UTF8.GetBytes(
        """{"type":"urn:urlshortener:error:not_found","title":"Not Found","status":404,"code":"not_found"}""");

    private static readonly byte[] UnavailableBody = Encoding.UTF8.GetBytes(
        """{"type":"urn:urlshortener:error:service_unavailable","title":"Service Unavailable","status":503,"code":"service_unavailable"}""");

    public static void MapRedirects(this WebApplication app)
    {
        app.MapGet("/", (HttpContext ctx) => WriteNotFound(ctx.Response));
        app.MapMethods("/{shortCode}", [HttpMethods.Get, HttpMethods.Head], HandleAsync);
    }

    /// <summary>
    /// GET /{shortCode}: 302 + Location for active, unexpired links; 404 for missing/expired/retired;
    /// 503 when no authoritative answer is possible. Caching headers:
    ///  * direct (no trusted edge):  Cache-Control: private, no-store
    ///  * via the trusted edge:      Cache-Control: public, max-age=0, s-maxage=min(EdgeMaxTtl, remaining lifetime)
    ///    and the edge's viewer-response function rewrites the browser-facing header to "private, no-store".
    /// </summary>
    private static async Task HandleAsync(string shortCode, HttpContext ctx, LinkResolver resolver, EdgeTrust edge,
        ClickCapture capture, CacheTtlPolicy ttl, TimeProvider time, AppMetrics metrics)
    {
        var started = Stopwatch.GetTimestamp();
        var resolution = await resolver.ResolveAsync(shortCode);
        var response = ctx.Response;
        var viaEdge = edge.IsTrusted(ctx.Request);

        switch (resolution.Kind)
        {
            case ResolutionKind.Redirect:
                response.StatusCode = StatusCodes.Status302Found;
                response.Headers.Location = resolution.LongUrl;
                var edgeTtl = viaEdge ? ttl.ForEdge(resolution.ExpiresAt, time.GetUtcNow()) : TimeSpan.Zero;
                response.Headers.CacheControl = edgeTtl > TimeSpan.Zero
                    ? string.Create(CultureInfo.InvariantCulture, $"public, max-age=0, s-maxage={(int)edgeTtl.TotalSeconds}")
                    : "private, no-store";
                if (HttpMethods.IsGet(ctx.Request.Method))
                {
                    capture.Record(ctx, shortCode, viaEdge);
                }

                break;

            case ResolutionKind.NotFound:
                await WriteNotFound(response);
                break;

            default:
                response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                response.Headers.CacheControl = "no-store";
                response.Headers.RetryAfter = "1";
                response.ContentType = "application/problem+json";
                await response.Body.WriteAsync(UnavailableBody);
                break;
        }

        metrics.RedirectDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, LinkResolver.OutcomeTag(resolution.Kind));
    }

    private static async Task WriteNotFound(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status404NotFound;
        response.Headers.CacheControl = "no-store"; // no negative caching at the browser or edge (see docs/caching.md)
        response.ContentType = "application/problem+json";
        await response.Body.WriteAsync(NotFoundBody);
    }
}

/// <summary>Identifies requests that came through our edge (CloudFront adds a secret custom origin header).</summary>
public sealed class EdgeTrust(IOptions<EdgeOptions> options)
{
    public const string SecretHeader = "X-Edge-Auth";
    public const string RequestIdHeader = "X-Edge-Request-Id";
    public const string CountryHeader = "CloudFront-Viewer-Country";
    private readonly byte[]? _secret = string.IsNullOrEmpty(options.Value.OriginSecret) ? null : Encoding.UTF8.GetBytes(options.Value.OriginSecret);

    public bool IsTrusted(HttpRequest request)
    {
        if (_secret is null || !request.Headers.TryGetValue(SecretHeader, out var value))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value.ToString()), _secret);
    }
}

/// <summary>
/// Count-once rule: when the request came through the trusted edge and the edge log is the capture
/// point (Analytics:EdgeCapturesClicks), the origin does NOT publish — the edge log already has this
/// click, whether it was an edge hit or miss. Otherwise the origin publishes; if both ever do, they share
/// the edge request id as event_id and the worker deduplicates.
/// </summary>
public sealed class ClickCapture(ClickEventFactory factory, IClickPublisher publisher, IOptions<AnalyticsOptions> options)
{
    public void Record(HttpContext ctx, string code, bool viaEdge)
    {
        if (viaEdge && options.Value.EdgeCapturesClicks)
        {
            return;
        }

        var request = ctx.Request;
        var degrade = publisher.FillRatio >= options.Value.DegradeAtFillRatio;
        var click = factory.Create(
            code,
            viaEdge ? request.Headers[EdgeTrust.RequestIdHeader].ToString() : null,
            source: "origin",
            cacheStatus: "origin",
            ctx.Connection.RemoteIpAddress,
            request.Headers.UserAgent.ToString(),
            request.Headers.Referer.ToString(),
            viaEdge ? request.Headers[EdgeTrust.CountryHeader].ToString() : null,
            degrade);
        publisher.TryPublish(click);
    }
}
