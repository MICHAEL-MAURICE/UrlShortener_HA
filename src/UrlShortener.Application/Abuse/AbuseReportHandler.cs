using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Accounts;
using UrlShortener.Domain.Codes;

namespace UrlShortener.Application.Abuse;

public sealed record AbuseReportCommand(string? Reason, string? Details);

/// <summary>
/// Anyone may report a link. Reports are rate limited per IP, stored in SQL for the trust &amp; safety
/// queue, and never disable a link automatically (an admin calls the disable endpoint).
/// Reporter IPs are stored only as a keyed hash.
/// </summary>
public sealed class AbuseReportHandler(
    ILinkStore store,
    IAbuseReportStore reports,
    IRateLimiter limiter,
    IOptions<QuotaOptions> quotas,
    IOptions<AnalyticsOptions> analytics,
    TimeProvider time,
    AppMetrics metrics)
{
    public static readonly IReadOnlySet<string> Reasons = new HashSet<string>(StringComparer.Ordinal)
        { "phishing", "malware", "spam", "illegal_content", "other" };

    public async Task<Result<long>> ReportAsync(string code, AbuseReportCommand cmd, Caller caller, CancellationToken ct)
    {
        if (cmd.Reason is null || !Reasons.Contains(cmd.Reason))
        {
            return AppError.Validation("invalid_reason", $"reason must be one of: {string.Join(", ", Reasons)}.");
        }

        if (cmd.Details is { Length: > 2000 })
        {
            return AppError.Validation("invalid_details", "details must be at most 2000 characters.");
        }

        if (!ShortCodeRules.IsValidPathCode(code))
        {
            return AppError.NotFound();
        }

        var decision = await limiter.AcquireAsync($"report:ip:{caller.ClientIp}", quotas.Value.AbuseReportsPerHourPerIp, TimeSpan.FromHours(1), ct).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            return new AppError(ErrorKind.QuotaExceeded, "quota_exceeded", "Too many abuse reports.", decision.RetryAfter);
        }

        try
        {
            if (await store.GetAsync(code, consistentRead: false, ct).ConfigureAwait(false) is null)
            {
                return AppError.NotFound();
            }
        }
        catch (DataStoreUnavailableException)
        {
            return AppError.Unavailable("store_unavailable", "Temporarily unavailable.", TimeSpan.FromSeconds(5));
        }

        var ipHash = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(analytics.Value.VisitorHashKey),
            Encoding.UTF8.GetBytes(caller.ClientIp)))[..16];
        var id = await reports.AddAsync(new AbuseReport(code, cmd.Reason, cmd.Details, caller.UserId, ipHash, time.GetUtcNow()), ct).ConfigureAwait(false);
        metrics.AbuseReports.Add(1, new KeyValuePair<string, object?>("reason", cmd.Reason));
        return id;
    }
}
