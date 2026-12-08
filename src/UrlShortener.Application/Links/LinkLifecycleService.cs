using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Application.Redirects;
using UrlShortener.Domain.Accounts;
using UrlShortener.Domain.Links;

namespace UrlShortener.Application.Links;

/// <summary>
/// Disable, soft delete and archive. Retirement order matters:
///  1. Conditional status change in the authoritative store (version + 1).
///  2. Redis: version-fenced tombstone with a long TTL (an in-flight fill carrying the old version is rejected).
///  3. Pub/sub to every redirect instance's L1 (installs a tombstone there too).
///  4. Edge purge, retried in the background; the edge TTL bound caps staleness if purges fail.
/// Retired codes keep their mapping item (or archive tombstone) forever, so they are never reissued.
/// </summary>
public sealed class LinkLifecycleService(
    ILinkStore store,
    IWriteLease lease,
    ILinkCache cache,
    IInvalidationPublisher invalidations,
    IEdgeCachePurger edge,
    ILinkIndex index,
    ILinkArchive archive,
    CacheTtlPolicy ttl,
    TimeProvider time,
    AppMetrics metrics,
    IOptions<CacheOptions> cacheOptions,
    ILogger<LinkLifecycleService> logger)
{
    private const int MaxVersionRetries = 3;

    public async Task<Result<LinkMapping>> GetAsync(string code, Caller caller, CancellationToken ct)
    {
        var mapping = await store.GetAsync(code, consistentRead: true, ct).ConfigureAwait(false);
        if (mapping is null)
        {
            return AppError.NotFound();
        }

        if (Authorize(mapping, caller) is { } denied)
        {
            return denied;
        }

        return mapping;
    }

    public Task<Result<LinkMapping>> DisableAsync(string code, Caller caller, string? reason, CancellationToken ct) =>
        RetireAsync(code, caller, LinkStatus.Disabled, reason ?? (caller.IsAdmin ? "abuse" : "owner"), ct);

    public Task<Result<LinkMapping>> DeleteAsync(string code, Caller caller, CancellationToken ct) =>
        RetireAsync(code, caller, LinkStatus.Deleted, "owner_deleted", ct);

    /// <summary>System archival of an old inactive (or long-expired) mapping. Keeps a tombstone that owns the code.</summary>
    public async Task<bool> ArchiveAsync(string code, CancellationToken ct)
    {
        var mapping = await store.GetAsync(code, consistentRead: true, ct).ConfigureAwait(false);
        if (mapping is null || mapping.Status == LinkStatus.Archived)
        {
            return false;
        }

        var now = time.GetUtcNow();
        if (!LinkMapping.CanTransition(mapping.Status, LinkStatus.Archived, mapping.IsExpired(now)) ||
            !(await lease.GetAsync(ct).ConfigureAwait(false)).HeldByThisRegion)
        {
            return false;
        }

        await archive.StoreAsync(mapping, now, ct).ConfigureAwait(false);
        var updated = await store.TransitionAsync(code, LinkStatus.Archived, "archived", mapping.Version, now, clearLongUrl: true, ct).ConfigureAwait(false);
        if (updated is null)
        {
            return false; // concurrent change; next archival run retries
        }

        await PropagateAsync(updated, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<Result<LinkMapping>> RetireAsync(string code, Caller caller, LinkStatus target, string reason, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; attempt < MaxVersionRetries; attempt++)
            {
                var mapping = await store.GetAsync(code, consistentRead: true, ct).ConfigureAwait(false);
                if (mapping is null)
                {
                    return AppError.NotFound();
                }

                if (Authorize(mapping, caller) is { } denied)
                {
                    return denied;
                }

                if (mapping.Status == target || mapping.Status == LinkStatus.Archived ||
                    (target == LinkStatus.Disabled && mapping.Status == LinkStatus.Deleted))
                {
                    await PropagateAsync(mapping, ct).ConfigureAwait(false); // idempotent re-propagation
                    return mapping;
                }

                var now = time.GetUtcNow();
                if (!LinkMapping.CanTransition(mapping.Status, target, mapping.IsExpired(now)))
                {
                    return new AppError(ErrorKind.Conflict, "invalid_transition", $"Cannot change a {mapping.Status} link to {target}.");
                }

                // Mapping writes happen only in the write-primary region (same fence as creation).
                var leaseState = await lease.GetAsync(ct).ConfigureAwait(false);
                if (!leaseState.HeldByThisRegion)
                {
                    return AppError.Unavailable("not_write_region", $"Writes are served by {leaseState.HolderRegion}.", TimeSpan.FromSeconds(5));
                }

                var updated = await store.TransitionAsync(code, target, reason, mapping.Version, now, clearLongUrl: false, ct).ConfigureAwait(false);
                if (updated is null)
                {
                    continue; // lost an optimistic race; re-read
                }

                metrics.LinksRetired.Add(1, new KeyValuePair<string, object?>("status", target.ToString()));
                await PropagateAsync(updated, ct).ConfigureAwait(false);
                return updated;
            }

            return AppError.Unavailable("concurrent_update", "The link is being modified concurrently; retry.", TimeSpan.FromSeconds(1));
        }
        catch (DataStoreUnavailableException)
        {
            return AppError.Unavailable("store_unavailable", "The mapping store is temporarily unavailable.", TimeSpan.FromSeconds(5));
        }
    }

    private async Task PropagateAsync(LinkMapping updated, CancellationToken ct)
    {
        var tombstone = CachedLink.From(updated);
        try
        {
            await cache.SetIfNotOlderAsync(tombstone, ttl.ForRedis(tombstone, time.GetUtcNow())).ConfigureAwait(false);
        }
        catch (CacheUnavailableException)
        {
            // Redis down: no Redis entry can be served either. When it recovers, entries written before
            // the outage expire within RedisPositiveTtl; to bound that, operators flush on recovery
            // (runbook) — see docs/caching.md "Redis recovery".
            logger.LogWarning("Could not write Redis tombstone for a retired link; relying on TTL bound and recovery flush");
        }

        try
        {
            await invalidations.PublishAsync(new LinkInvalidation(updated.ShortCode, updated.Version, tombstone.State)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "L1 invalidation publish failed; L1 entries expire within {Ttl}", cacheOptions.Value.LocalTtl);
        }

        edge.RequestPurge(updated.ShortCode);

        try
        {
            await index.RecordStatusAsync(updated.ShortCode, updated.Status, updated.UpdatedAt, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            metrics.IndexFailures.Add(1);
            logger.LogWarning(ex, "Ownership index status update failed");
        }
    }

    /// <summary>Owner or admin. Anonymous-created links have no owner: only admins can manage them.</summary>
    internal static AppError? Authorize(LinkMapping mapping, Caller caller)
    {
        if (caller.IsAdmin || mapping.IsOwnedBy(caller.UserId))
        {
            return null;
        }

        if (!caller.IsAuthenticated)
        {
            return AppError.Unauthenticated("An API key is required to manage or view this link.");
        }

        return AppError.Forbidden(mapping.UserId is null
            ? "Links created anonymously can only be managed by administrators."
            : "Only the link owner can access this link.");
    }
}
