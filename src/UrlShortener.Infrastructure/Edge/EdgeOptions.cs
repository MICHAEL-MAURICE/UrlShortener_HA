namespace UrlShortener.Infrastructure.Edge;

public enum EdgeMode
{
    None,       // no shared cache in front (purges are no-ops)
    Emulator,   // local edge emulator (docker compose)
    CloudFront, // production
}

public sealed class EdgeOptions
{
    public const string Section = "Edge";

    public EdgeMode Mode { get; set; } = EdgeMode.None;

    /// <summary>Shared secret the edge adds to origin requests (CloudFront custom origin header). Identifies trusted edge traffic.</summary>
    public string? OriginSecret { get; set; }

    public string? EmulatorPurgeUrl { get; set; }
    public string? EmulatorPurgeToken { get; set; }
    public string? CloudFrontDistributionId { get; set; }

    /// <summary>Purge batching window (CloudFront accepts up to 3000 paths per invalidation).</summary>
    public int BatchWindowMs { get; set; } = 250;
}
