using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using UrlShortener.Application.Common;

namespace UrlShortener.ServiceDefaults;

/// <summary>One error shape for every endpoint: RFC 9457 problem details + a stable "code" extension.</summary>
public static class ErrorResults
{
    public static int StatusFor(ErrorKind kind) => kind switch
    {
        ErrorKind.Validation => StatusCodes.Status400BadRequest,
        ErrorKind.Unauthenticated => StatusCodes.Status401Unauthorized,
        ErrorKind.Forbidden or ErrorKind.Blocked => StatusCodes.Status403Forbidden,
        ErrorKind.NotFound => StatusCodes.Status404NotFound,
        ErrorKind.Conflict => StatusCodes.Status409Conflict,
        ErrorKind.QuotaExceeded => StatusCodes.Status429TooManyRequests,
        ErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError,
    };

    public static IResult Problem(AppError error, HttpContext ctx)
    {
        var status = StatusFor(error.Kind);
        if (error.RetryAfter is { } retry)
        {
            ctx.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (status == StatusCodes.Status401Unauthorized)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
        }

        return Results.Problem(Build(status, error.Code, error.Message, ctx));
    }

    public static ProblemDetails Build(int status, string code, string? detail, HttpContext ctx)
    {
        var pd = new ProblemDetails
        {
            Status = status,
            Title = ReasonPhrase(status),
            Detail = detail,
            Type = $"urn:urlshortener:error:{code}",
        };
        pd.Extensions["code"] = code;
        pd.Extensions["trace_id"] = Activity.Current?.TraceId.ToString() ?? ctx.TraceIdentifier;
        return pd;
    }

    public static string DefaultCode(int status) => status switch
    {
        400 => "malformed_request",
        401 => "unauthenticated",
        403 => "forbidden",
        404 => "not_found",
        405 => "method_not_allowed",
        409 => "conflict",
        413 => "payload_too_large",
        415 => "unsupported_media_type",
        429 => "quota_exceeded",
        503 => "service_unavailable",
        _ => "internal_error",
    };

    private static string ReasonPhrase(int status) => Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status) is { Length: > 0 } p ? p : "Error";
}
