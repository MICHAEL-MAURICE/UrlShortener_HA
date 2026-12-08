namespace UrlShortener.Domain.Links;

/// <summary>
/// Lifecycle. Only <see cref="Active"/> links redirect. Every other state is terminal with respect to
/// serving: a retired code is never reactivated and never reissued — the mapping item (or its archived
/// tombstone) keeps owning the primary key forever.
/// </summary>
public enum LinkStatus
{
    Active = 0,
    Disabled = 1, // owner or abuse team turned it off
    Deleted = 2,  // owner soft-deleted it
    Archived = 3, // long_url moved to cold storage; tombstone remains
}
