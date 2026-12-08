using System.Net;
using System.Net.Sockets;

namespace UrlShortener.Domain.Links;

/// <summary>
/// Structural validation of a destination URL. Reputation/blocklist checks happen in the application
/// layer; this type only decides whether the input is a well-formed, publicly routable HTTP(S) URL.
/// </summary>
public static class DestinationUrl
{
    public const int MaxLength = 2048;

    public static DestinationCheck Validate(string? raw, IReadOnlyCollection<string> ownHosts)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DestinationCheck.Malformed("long_url is required.");
        }

        raw = raw.Trim();
        if (raw.Length > MaxLength)
        {
            return DestinationCheck.Malformed($"long_url must be at most {MaxLength} characters.");
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return DestinationCheck.Malformed("long_url must be an absolute URL.");
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return DestinationCheck.Malformed("long_url must use http or https.");
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            return DestinationCheck.Malformed("long_url must include a host.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            // Credentials in URLs are a classic phishing disguise (https://bank.com@evil.test/).
            return DestinationCheck.Blocked("credentials_in_url", "URLs containing credentials are not allowed.");
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (IsNonPublicHost(host))
        {
            return DestinationCheck.Blocked("non_public_host", "Destination must be a public internet host.");
        }

        foreach (var own in ownHosts)
        {
            if (host.Equals(own, StringComparison.OrdinalIgnoreCase))
            {
                return DestinationCheck.Blocked("redirect_loop", "Destination must not point at this shortener.");
            }
        }

        return DestinationCheck.Valid(uri, host);
    }

    private static bool IsNonPublicHost(string host)
    {
        if (host is "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal) ||
            !host.Contains('.') && !IPAddress.TryParse(host, out _))
        {
            return true;
        }

        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return false;
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) ||
                   (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || b[0] >= 224;
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast ||
               ip.IsIPv4MappedToIPv6 && IsNonPublicHost(ip.MapToIPv4().ToString());
    }
}

public sealed record DestinationCheck(bool IsValid, Uri? Uri, string? Host, string? BlockReason, string? Error)
{
    public bool IsBlocked => BlockReason is not null;

    public static DestinationCheck Valid(Uri uri, string host) => new(true, uri, host, null, null);

    public static DestinationCheck Malformed(string error) => new(false, null, null, null, error);

    public static DestinationCheck Blocked(string reason, string error) => new(false, null, null, reason, error);
}
