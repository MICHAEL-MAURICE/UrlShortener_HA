using System.Net;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;

namespace UrlShortener.Infrastructure.Geo;

public sealed class GeoOptions
{
    public const string Section = "Geo";

    /// <summary>"cidr=CC" entries. Production replaces this with a licensed GeoIP database (e.g. MaxMind GeoLite2) behind the same port.</summary>
    public string[] Ranges { get; set; } = [];
}

/// <summary>
/// Fallback geo lookup for origin-captured clicks (edge-captured clicks already carry the edge's
/// viewer country). Works on the truncated /24 or /48 prefix — never on a full IP.
/// </summary>
internal sealed class CidrCountryResolver(IOptions<GeoOptions> options) : ICountryResolver
{
    private readonly (IPNetwork Network, string Country)[] _ranges = options.Value.Ranges
        .Select(r => r.Split('=', 2))
        .Where(p => p.Length == 2 && IPNetwork.TryParse(p[0].Trim(), out _))
        .Select(p => (IPNetwork.Parse(p[0].Trim()), p[1].Trim().ToUpperInvariant()))
        .ToArray();

    public string? Resolve(string? ipPrefix)
    {
        if (ipPrefix is null)
        {
            return null;
        }

        var slash = ipPrefix.IndexOf('/');
        if (!IPAddress.TryParse(slash < 0 ? ipPrefix : ipPrefix[..slash], out var ip))
        {
            return null;
        }

        foreach (var (network, country) in _ranges)
        {
            if (network.Contains(ip))
            {
                return country;
            }
        }

        return null;
    }
}
