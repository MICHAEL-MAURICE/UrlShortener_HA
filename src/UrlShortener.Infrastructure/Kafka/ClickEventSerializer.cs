using System.Text.Json;
using UrlShortener.Domain.Analytics;

namespace UrlShortener.Infrastructure.Kafka;

/// <summary>Wire format of the click stream (JSON, snake_case). Schema: docs/data-model.md#click-event.</summary>
public static class ClickEventSerializer
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static byte[] Serialize(ClickEvent e) => JsonSerializer.SerializeToUtf8Bytes(e, Options);

    public static ClickEvent? TryDeserialize(byte[]? bytes)
    {
        if (bytes is null)
        {
            return null;
        }

        try
        {
            var e = JsonSerializer.Deserialize<ClickEvent>(bytes, Options);
            return e is { EventId.Length: > 0, ShortCode.Length: > 0 } ? e : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
