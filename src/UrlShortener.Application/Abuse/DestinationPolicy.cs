using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Links;

namespace UrlShortener.Application.Abuse;

/// <summary>
/// Destination checks performed synchronously at creation time: structure (DestinationUrl) and
/// reputation (blocked domain list, matched on the host and every parent domain).
/// An outbound scanner is intentionally NOT on this path (see docs/security.md).
/// </summary>
public sealed class DestinationPolicy(IBlockedDomainProvider blocklist, IOptions<LinkOptions> options, AppMetrics metrics)
{
    private readonly string[] _ownHosts = BuildOwnHosts(options.Value);

    public async Task<DestinationVerdict> EvaluateAsync(string? longUrl, CancellationToken ct)
    {
        var check = DestinationUrl.Validate(longUrl, _ownHosts);
        if (check.IsBlocked)
        {
            metrics.AbuseBlocks.Add(1, new KeyValuePair<string, object?>("reason", check.BlockReason));
            return DestinationVerdict.Block(check.Error!);
        }

        if (!check.IsValid)
        {
            return DestinationVerdict.Invalid(check.Error!);
        }

        var blocked = await blocklist.GetAsync(ct).ConfigureAwait(false);
        var host = check.Host!;
        while (true)
        {
            if (blocked.Contains(host))
            {
                metrics.AbuseBlocks.Add(1, new KeyValuePair<string, object?>("reason", "blocklist"));
                return DestinationVerdict.Block("Destination is on the blocked list.");
            }

            var dot = host.IndexOf('.');
            if (dot < 0)
            {
                break;
            }

            host = host[(dot + 1)..];
        }

        return DestinationVerdict.Allow(check.Uri!.AbsoluteUri);
    }

    private static string[] BuildOwnHosts(LinkOptions o)
    {
        var hosts = new List<string>(o.AdditionalOwnHosts);
        if (Uri.TryCreate(o.PublicBaseUrl, UriKind.Absolute, out var u) && u.Host is not "localhost")
        {
            hosts.Add(u.Host);
        }

        return [.. hosts];
    }
}

public sealed record DestinationVerdict(bool Allowed, bool IsBlocked, string? NormalizedUrl, string? Error)
{
    public static DestinationVerdict Allow(string url) => new(true, false, url, null);
    public static DestinationVerdict Invalid(string error) => new(false, false, null, error);
    public static DestinationVerdict Block(string error) => new(false, true, null, error);
}
