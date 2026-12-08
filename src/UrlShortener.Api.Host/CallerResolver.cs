using UrlShortener.Application.Common;
using UrlShortener.Domain.Accounts;
using UrlShortener.Infrastructure.Postgres;

namespace UrlShortener.Api.Host;

/// <summary>
/// Authentication: optional API key in "Authorization: Bearer &lt;key&gt;" or "X-Api-Key".
/// No key → anonymous caller (quota per client IP). A key that does not match → 401 (never a silent
/// downgrade to anonymous). The client IP comes from the connection after the forwarded-headers
/// middleware, which only honours X-Forwarded-For from Network:TrustedProxies.
/// </summary>
public sealed class CallerResolver(PgAccountDirectory accounts)
{
    public async Task<Result<Caller>> ResolveAsync(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var key = ExtractKey(ctx.Request);
        if (key is null)
        {
            return Caller.Anonymous(ip);
        }

        var account = await accounts.FindByApiKeyAsync(key, ctx.RequestAborted);
        if (account is null)
        {
            return AppError.Unauthenticated("Invalid API key.");
        }

        return new Caller(account.Id, account.Plan, account.IsAdmin, ip, account.QuotaOverridePerHour);
    }

    private static string? ExtractKey(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = auth["Bearer ".Length..].Trim();
            return token.Length > 0 ? token : null;
        }

        var header = request.Headers["X-Api-Key"].ToString();
        return header.Length > 0 ? header : null;
    }
}
