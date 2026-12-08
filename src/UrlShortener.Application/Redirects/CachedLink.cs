using UrlShortener.Domain.Links;

namespace UrlShortener.Application.Redirects;

public enum CachedState : byte
{
    Active = 1,   // servable unless expired (expiry is re-checked on every serve)
    Missing = 2,  // authoritative miss (negative entry), version 0
    Inactive = 3, // disabled / deleted / archived tombstone
}

/// <summary>
/// The value stored in every cache layer (L1 in-process, Redis, edge decision). It always carries
/// state, version and expiry so status and expiry are enforced on cached paths, not just on store reads.
/// </summary>
public sealed record CachedLink(string Code, long Version, CachedState State, string? LongUrl, DateTimeOffset? ExpiresAt)
{
    public static CachedLink From(LinkMapping m) => m.IsActive && m.LongUrl is not null
        ? new CachedLink(m.ShortCode, m.Version, CachedState.Active, m.LongUrl, m.ExpiresAt)
        : new CachedLink(m.ShortCode, m.Version, CachedState.Inactive, null, null);

    public static CachedLink Missing(string code) => new(code, 0, CachedState.Missing, null, null);

    public bool IsServable(DateTimeOffset now) =>
        State == CachedState.Active && LongUrl is not null && (ExpiresAt is null || ExpiresAt > now);
}
