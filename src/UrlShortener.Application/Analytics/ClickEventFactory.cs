using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Analytics;

namespace UrlShortener.Application.Analytics;

/// <summary>
/// Minimal capture on the redirect path: no I/O, no parsing beyond IP truncation, one HMAC.
/// The edge log bridge uses the same rules so events from both capture points are comparable.
/// </summary>
public sealed class ClickEventFactory
{
    private readonly byte[] _key;
    private readonly TimeProvider _time;

    public ClickEventFactory(IOptions<AnalyticsOptions> options, TimeProvider time)
    {
        _key = SHA256.HashData(Encoding.UTF8.GetBytes(options.Value.VisitorHashKey));
        _time = time;
    }

    public ClickEvent Create(string code, string? edgeRequestId, string source, string cacheStatus, IPAddress? ip,
        string? userAgent, string? referrer, string? country, bool degrade)
    {
        var eventId = string.IsNullOrEmpty(edgeRequestId) ? Guid.CreateVersion7().ToString("N") : edgeRequestId;
        return new ClickEvent(
            eventId,
            code,
            _time.GetUtcNow(),
            source,
            cacheStatus,
            TruncateIp(ip),
            VisitorHash(ip, userAgent),
            degrade ? null : Clip(userAgent, 512),
            degrade ? null : Clip(referrer, 1024),
            country is { Length: 2 } ? country.ToUpperInvariant() : null,
            degrade);
    }

    public ulong VisitorHash(IPAddress? ip, string? userAgent)
    {
        var input = Encoding.UTF8.GetBytes($"{ip}|{userAgent}");
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_key, input, mac);
        return BinaryPrimitives.ReadUInt64BigEndian(mac);
    }

    /// <summary>/24 for IPv4, /48 for IPv6 — enough for country lookup, not enough to identify a host.</summary>
    public static string? TruncateIp(IPAddress? ip)
    {
        if (ip is null)
        {
            return null;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            bytes[3] = 0;
            return $"{new IPAddress(bytes)}/24";
        }

        for (var i = 6; i < bytes.Length; i++)
        {
            bytes[i] = 0;
        }

        return $"{new IPAddress(bytes)}/48";
    }

    private static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
