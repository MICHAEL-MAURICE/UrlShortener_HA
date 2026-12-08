namespace UrlShortener.Domain.Links;

/// <summary>
/// The URL mapping record (NoSQL item, primary key = ShortCode). Deliberately contains no click
/// counters: analytics live in a separate reporting store so the hot read item never takes writes
/// on redirect.
/// <see cref="Version"/> increases on every state change and fences cache fills: a cache entry may
/// only be replaced by an entry with an equal or higher version.
/// </summary>
public sealed record LinkMapping(
    string ShortCode,
    string? LongUrl,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? UserId,
    bool IsCustom,
    LinkStatus Status,
    long Version,
    DateTimeOffset UpdatedAt,
    string? CreatedRegion,
    string? StatusReason)
{
    public bool IsActive => Status == LinkStatus.Active;

    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } e && e <= now;

    public bool IsServable(DateTimeOffset now) => IsActive && !IsExpired(now) && LongUrl is not null;

    public bool IsOwnedBy(string? userId) => UserId is not null && userId is not null && string.Equals(UserId, userId, StringComparison.Ordinal);

    public static LinkMapping NewActive(string code, string longUrl, DateTimeOffset now, DateTimeOffset? expiresAt,
        string? userId, bool isCustom, string? region) =>
        new(code, longUrl, now, expiresAt, userId, isCustom, LinkStatus.Active, 1, now, region, null);

    /// <summary>Validates a lifecycle transition. Retired states never go back to Active.</summary>
    public static bool CanTransition(LinkStatus from, LinkStatus to, bool expired) => (from, to) switch
    {
        (LinkStatus.Active, LinkStatus.Disabled) => true,
        (LinkStatus.Active, LinkStatus.Deleted) => true,
        (LinkStatus.Disabled, LinkStatus.Deleted) => true,
        (LinkStatus.Active, LinkStatus.Archived) => expired,
        (LinkStatus.Disabled, LinkStatus.Archived) => true,
        (LinkStatus.Deleted, LinkStatus.Archived) => true,
        _ => false,
    };
}
