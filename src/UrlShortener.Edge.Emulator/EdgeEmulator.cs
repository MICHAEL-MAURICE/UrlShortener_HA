using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Analytics;

namespace UrlShortener.Edge.Emulator;

public sealed class EdgeEmulatorOptions
{
    public const string Section = "EdgeEmulator";

    public string RedirectOrigin { get; set; } = "http://redirect:8080";
    public string ApiOrigin { get; set; } = "http://api:8080";
    public string OriginSecret { get; set; } = "local-edge-secret";
    public string PurgeToken { get; set; } = "local-purge-token";
    public int MaxEntries { get; set; } = 100_000;

    /// <summary>Emulates CloudFront real-time logs → stream. When false the edge does not record clicks (origin must).</summary>
    public bool LogClicks { get; set; } = true;

    /// <summary>Emulator-only: honour X-Emulator-Viewer-Country / X-Emulator-Client-IP so tests can simulate geography and distinct visitors.</summary>
    public bool AllowSimulationHeaders { get; set; } = true;
}

public sealed record CachedResponse(int Status, string? Location, string? CacheControl, DateTimeOffset StoredAt, DateTimeOffset ExpiresAt);

/// <summary>Shared cache keyed by the exact, case-sensitive path (query strings are not part of the key and not forwarded).</summary>
public sealed class EdgeCache(IOptions<EdgeEmulatorOptions> options)
{
    private readonly ConcurrentDictionary<string, CachedResponse> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<CachedResponse>>> _inflight = new(StringComparer.Ordinal);
    public long Hits;
    public long Misses;
    public long Purged;

    public int Count => _entries.Count;

    public bool TryGet(string key, DateTimeOffset now, out CachedResponse entry)
    {
        if (_entries.TryGetValue(key, out entry!) && entry.ExpiresAt > now)
        {
            return true;
        }

        return false;
    }

    public void Store(string key, CachedResponse entry)
    {
        if (_entries.Count >= options.Value.MaxEntries)
        {
            _entries.Clear(); // crude bound; real CDNs evict LRU
        }

        _entries[key] = entry;
    }

    public int Invalidate(IEnumerable<string> paths)
    {
        var n = 0;
        foreach (var p in paths)
        {
            if (p.EndsWith('*'))
            {
                var prefix = p[..^1];
                foreach (var k in _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    n += _entries.TryRemove(k, out _) ? 1 : 0;
                }
            }
            else
            {
                n += _entries.TryRemove(p, out _) ? 1 : 0;
            }
        }

        Interlocked.Add(ref Purged, n);
        return n;
    }

    /// <summary>Request collapsing: concurrent misses for one key make a single origin request.</summary>
    public Task<CachedResponse> Collapse(string key, Func<Task<CachedResponse>> fetch)
    {
        var mine = new Lazy<Task<CachedResponse>>(fetch);
        var winner = _inflight.GetOrAdd(key, mine);
        var task = winner.Value;
        if (ReferenceEquals(winner, mine))
        {
            task.ContinueWith(_ => _inflight.TryRemove(KeyValuePair.Create(key, winner)), TaskScheduler.Default);
        }

        return task;
    }
}

public static partial class EdgeEmulator
{
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
        { "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Proxy-Authorization", "Proxy-Authenticate", "Host" };

    [GeneratedRegex(@"s-maxage=(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SMaxAge();

    public static void MapEdge(this WebApplication app)
    {
        app.MapGet("/_edge/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/_edge/stats", (EdgeCache cache) => Results.Ok(new { entries = cache.Count, hits = cache.Hits, misses = cache.Misses, purged = cache.Purged }));
        app.MapPost("/_edge/invalidate", (InvalidationRequest body, HttpContext ctx, EdgeCache cache, IOptions<EdgeEmulatorOptions> o) =>
        {
            if (ctx.Request.Headers.Authorization.ToString() != $"Bearer {o.Value.PurgeToken}")
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var removed = cache.Invalidate(body.Paths ?? []);
            return Results.Json(new { id = Guid.NewGuid().ToString("N"), status = "Completed", paths = body.Paths, removed }, statusCode: 201);
        });

        app.Map("/{**path}", HandleAsync);
    }

    private static async Task HandleAsync(HttpContext ctx, IHttpClientFactory factory, EdgeCache cache, IOptions<EdgeEmulatorOptions> options,
        ClickEventFactory clicks, IClickPublisher publisher, TimeProvider time)
    {
        var o = options.Value;
        var path = ctx.Request.Path.Value ?? "/";
        var requestId = Convert.ToBase64String(Guid.NewGuid().ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var clientIp = ResolveClientIp(ctx, o);
        var country = o.AllowSimulationHeaders && ctx.Request.Headers["X-Emulator-Viewer-Country"].ToString() is { Length: 2 } c ? c.ToUpperInvariant() : null;
        ctx.Response.Headers["X-Edge-Request-Id"] = requestId;

        // Behaviour 1: API — no caching, forward everything (CloudFront "CachingDisabled" + AllViewer policy).
        if (path.StartsWith("/api/", StringComparison.Ordinal) || path.StartsWith("/openapi/", StringComparison.Ordinal))
        {
            await ProxyPassThroughAsync(ctx, factory, o.ApiOrigin, clientIp, requestId, country, o);
            return;
        }

        // Behaviour 2: redirects — GET/HEAD on a single path segment are cacheable; everything else passes through.
        var isRedirectPath = (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) &&
                             path.Length > 1 && path.IndexOf('/', 1) < 0;
        if (!isRedirectPath)
        {
            await ProxyPassThroughAsync(ctx, factory, o.RedirectOrigin, clientIp, requestId, country, o);
            return;
        }

        var now = time.GetUtcNow();
        string cacheStatus;
        CachedResponse response;
        if (cache.TryGet(path, now, out var hit))
        {
            Interlocked.Increment(ref cache.Hits);
            cacheStatus = "hit";
            response = hit;
            ctx.Response.Headers.Age = ((int)(now - hit.StoredAt).TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            Interlocked.Increment(ref cache.Misses);
            cacheStatus = "miss";
            try
            {
                response = await cache.Collapse(path, () => FetchAndMaybeStoreAsync(path, factory, cache, o, clientIp, requestId, country, ctx, time));
            }
            catch (Exception)
            {
                ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }
        }

        ctx.Response.StatusCode = response.Status;
        if (response.Location is not null)
        {
            ctx.Response.Headers.Location = response.Location;
        }

        // Viewer-response function: browsers must never reuse a tracked redirect, whatever the edge TTL is.
        ctx.Response.Headers.CacheControl = response.Status is >= 300 and < 400 ? "private, no-store" : response.CacheControl ?? "no-store";
        ctx.Response.Headers["X-Cache"] = cacheStatus == "hit" ? "Hit from edge-emulator" : "Miss from edge-emulator";

        // Real-time log → stream: one record per served redirect (hit or miss); event_id = edge request id.
        if (o.LogClicks && response.Status == StatusCodes.Status302Found && HttpMethods.IsGet(ctx.Request.Method))
        {
            var degrade = publisher.FillRatio >= 0.8;
            publisher.TryPublish(clicks.Create(path[1..], requestId, "edge", cacheStatus, clientIp,
                ctx.Request.Headers.UserAgent.ToString(), ctx.Request.Headers.Referer.ToString(), country, degrade));
        }
    }

    private static async Task<CachedResponse> FetchAndMaybeStoreAsync(string path, IHttpClientFactory factory, EdgeCache cache,
        EdgeEmulatorOptions o, IPAddress? clientIp, string requestId, string? country, HttpContext ctx, TimeProvider time)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, o.RedirectOrigin.TrimEnd('/') + path);
        AddOriginHeaders(request, o, clientIp, requestId, country);
        CopyIfPresent(ctx, request, "User-Agent");
        CopyIfPresent(ctx, request, "Referer");
        using var response = await factory.CreateClient("origin").SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        var now = time.GetUtcNow();
        var cacheControl = response.Headers.CacheControl?.ToString();
        var entry = new CachedResponse((int)response.StatusCode, response.Headers.Location?.OriginalString, cacheControl, now, now);
        if (response.StatusCode == HttpStatusCode.Redirect && cacheControl is not null &&
            cacheControl.Contains("public", StringComparison.OrdinalIgnoreCase) &&
            SMaxAge().Match(cacheControl) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var seconds) && seconds > 0)
        {
            entry = entry with { ExpiresAt = now.AddSeconds(seconds) };
            cache.Store(path, entry);
        }

        return entry;
    }

    private static async Task ProxyPassThroughAsync(HttpContext ctx, IHttpClientFactory factory, string origin, IPAddress? clientIp,
        string requestId, string? country, EdgeEmulatorOptions o)
    {
        using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), origin.TrimEnd('/') + ctx.Request.Path + ctx.Request.QueryString);
        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
        {
            request.Content = new StreamContent(ctx.Request.Body);
        }

        foreach (var (name, value) in ctx.Request.Headers)
        {
            if (HopByHop.Contains(name) || name.StartsWith("X-Forwarded", StringComparison.OrdinalIgnoreCase) || name.StartsWith("X-Edge", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!request.Headers.TryAddWithoutValidation(name, value.ToArray()))
            {
                request.Content?.Headers.TryAddWithoutValidation(name, value.ToArray());
            }
        }

        AddOriginHeaders(request, o, clientIp, requestId, country);
        using var response = await factory.CreateClient("origin").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        ctx.Response.StatusCode = (int)response.StatusCode;
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            if (!HopByHop.Contains(name))
            {
                ctx.Response.Headers[name] = values.ToArray();
            }
        }

        ctx.Response.Headers["X-Cache"] = "Miss from edge-emulator (not cacheable)";
        await response.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    private static void AddOriginHeaders(HttpRequestMessage request, EdgeEmulatorOptions o, IPAddress? clientIp, string requestId, string? country)
    {
        request.Headers.TryAddWithoutValidation("X-Edge-Auth", o.OriginSecret);
        request.Headers.TryAddWithoutValidation("X-Edge-Request-Id", requestId);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp?.ToString() ?? "");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        if (country is not null)
        {
            request.Headers.TryAddWithoutValidation("CloudFront-Viewer-Country", country);
        }
    }

    private static void CopyIfPresent(HttpContext ctx, HttpRequestMessage request, string header)
    {
        if (ctx.Request.Headers.TryGetValue(header, out var v))
        {
            request.Headers.TryAddWithoutValidation(header, v.ToArray());
        }
    }

    private static IPAddress? ResolveClientIp(HttpContext ctx, EdgeEmulatorOptions o) =>
        o.AllowSimulationHeaders && IPAddress.TryParse(ctx.Request.Headers["X-Emulator-Client-IP"].ToString(), out var simulated)
            ? simulated
            : ctx.Connection.RemoteIpAddress;

    public sealed record InvalidationRequest(string[]? Paths);
}
