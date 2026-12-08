using UrlShortener.Application.Abstractions;
using UrlShortener.Domain.Analytics;

namespace UrlShortener.Application.Analytics;

/// <summary>Worker-side enrichment: country, device class and referrer domain. Raw UA/referrer are not persisted.</summary>
public sealed class ClickEnricher(ICountryResolver countries)
{
    public const string UnknownCountry = "ZZ";

    private static readonly string[] BotMarkers =
        ["bot", "crawler", "spider", "slurp", "facebookexternalhit", "preview", "curl/", "wget/", "python-requests", "httpclient", "headless"];

    public EnrichedClick Enrich(ClickEvent e) => new(
        e.EventId,
        e.ShortCode,
        e.OccurredAt,
        NormalizeCountry(e.Country) ?? NormalizeCountry(countries.Resolve(e.IpPrefix)) ?? UnknownCountry,
        ClassifyDevice(e.UserAgent, e.Degraded),
        NormalizeReferrer(e.Referrer, e.Degraded),
        e.VisitorHash,
        e.Source);

    public static string ClassifyDevice(string? ua, bool degraded = false)
    {
        if (string.IsNullOrWhiteSpace(ua))
        {
            return degraded ? "unrecorded" : "unknown";
        }

        foreach (var marker in BotMarkers)
        {
            if (ua.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return "bot";
            }
        }

        if (ua.Contains("iPad", StringComparison.Ordinal) || ua.Contains("Tablet", StringComparison.OrdinalIgnoreCase) ||
            (ua.Contains("Android", StringComparison.Ordinal) && !ua.Contains("Mobile", StringComparison.Ordinal)))
        {
            return "tablet";
        }

        if (ua.Contains("Mobi", StringComparison.Ordinal) || ua.Contains("iPhone", StringComparison.Ordinal) ||
            ua.Contains("Android", StringComparison.Ordinal))
        {
            return "mobile";
        }

        return "desktop";
    }

    public static string NormalizeReferrer(string? referrer, bool degraded = false)
    {
        if (string.IsNullOrWhiteSpace(referrer))
        {
            return degraded ? "(unrecorded)" : "(direct)";
        }

        if (!Uri.TryCreate(referrer, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return "(invalid)";
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    private static string? NormalizeCountry(string? c) =>
        c is { Length: 2 } && char.IsAsciiLetter(c[0]) && char.IsAsciiLetter(c[1]) ? c.ToUpperInvariant() : null;
}
