using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Abuse;
using UrlShortener.Application.Common;
using UrlShortener.Application.Redirects;
using UrlShortener.Domain.Accounts;
using UrlShortener.Domain.Codes;
using UrlShortener.Domain.Links;

namespace UrlShortener.Application.Links;

public sealed record CreateLinkCommand(string? LongUrl, string? CustomAlias, DateTimeOffset? ExpiresAt, long? ExpiresInSeconds);

/// <summary>
/// Creation: validation → abuse checks → quota → write-lease check → ID/alias reservation →
/// durable conditional write → best-effort cache warm + invalidation + SQL index.
/// Every successful request without an alias gets a NEW code, even for a URL shortened before,
/// so each link keeps its own analytics and lifecycle.
/// </summary>
public sealed class CreateLinkHandler(
    ILinkStore store,
    IIdAllocator ids,
    CodePermutation permutation,
    IWriteLease lease,
    IRateLimiter limiter,
    DestinationPolicy destinations,
    ILinkCache cache,
    IInvalidationPublisher invalidations,
    ILinkIndex index,
    CacheTtlPolicy ttl,
    IOptions<LinkOptions> linkOptions,
    IOptions<QuotaOptions> quotaOptions,
    IOptions<RegionOptions> regionOptions,
    TimeProvider time,
    AppMetrics metrics,
    ILogger<CreateLinkHandler> logger)
{
    private readonly LinkOptions _links = linkOptions.Value;
    private readonly QuotaOptions _quotas = quotaOptions.Value;

    public async Task<Result<LinkMapping>> HandleAsync(CreateLinkCommand cmd, Caller caller, CancellationToken ct)
    {
        // 1. Validation (400) — cheap and side-effect free.
        if (cmd.CustomAlias is not null)
        {
            var alias = ShortCodeRules.ValidateAlias(cmd.CustomAlias);
            if (!alias.IsValid)
            {
                return AppError.Validation("invalid_alias", alias.Error!);
            }
        }

        var now = Truncate(time.GetUtcNow());
        var expiry = ResolveExpiry(cmd, now);
        if (expiry.Error is not null)
        {
            return expiry.Error;
        }

        // 2. Abuse checks (400 malformed / 403 blocked).
        var verdict = await destinations.EvaluateAsync(cmd.LongUrl, ct).ConfigureAwait(false);
        if (verdict.IsBlocked)
        {
            return new AppError(ErrorKind.Blocked, "destination_blocked", verdict.Error!);
        }

        if (!verdict.Allowed)
        {
            return AppError.Validation("invalid_url", verdict.Error!);
        }

        // 3. Quota (429) — distributed across replicas.
        var limit = caller.QuotaOverridePerHour ?? caller.Plan switch
        {
            PlanTier.Premium => _quotas.PremiumPerHour,
            PlanTier.Registered => _quotas.RegisteredPerHour,
            _ => _quotas.AnonymousPerHour,
        };
        var bucket = caller.IsAuthenticated ? $"create:user:{caller.UserId}" : $"create:ip:{caller.ClientIp}";
        var decision = await limiter.AcquireAsync(bucket, limit, _quotas.Window, ct).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            metrics.QuotaRejections.Add(1, new KeyValuePair<string, object?>("plan", caller.Plan.ToString()));
            return new AppError(ErrorKind.QuotaExceeded, "quota_exceeded",
                $"Creation quota of {limit} per {_quotas.Window.TotalMinutes:0} minutes exceeded.", decision.RetryAfter);
        }

        // 4. Fencing: only the region holding the write lease may reserve codes.
        WriteLeaseState leaseState;
        try
        {
            leaseState = await lease.GetAsync(ct).ConfigureAwait(false);
        }
        catch (DataStoreUnavailableException)
        {
            return AppError.Unavailable("store_unavailable", "Link creation is temporarily unavailable.", TimeSpan.FromSeconds(5));
        }

        if (!leaseState.HeldByThisRegion)
        {
            return AppError.Unavailable("not_write_region",
                $"This region is not the write primary (lease held by {leaseState.HolderRegion}).", TimeSpan.FromSeconds(5));
        }

        // 5. Reservation + durable conditional write.
        Result<LinkMapping> created;
        try
        {
            created = cmd.CustomAlias is not null
                ? await ReserveAliasAsync(cmd.CustomAlias, verdict.NormalizedUrl!, now, expiry.Value, caller, ct).ConfigureAwait(false)
                : await ReserveGeneratedAsync(verdict.NormalizedUrl!, now, expiry.Value, caller, ct).ConfigureAwait(false);
        }
        catch (DataStoreUnavailableException)
        {
            return AppError.Unavailable("store_unavailable", "Link creation is temporarily unavailable.", TimeSpan.FromSeconds(5));
        }
        catch (IdAllocationUnavailableException ex)
        {
            logger.LogError("ID allocation failed: {Reason}", ex.Message);
            return AppError.Unavailable("id_allocation_unavailable", "Link creation is temporarily unavailable.", TimeSpan.FromSeconds(5));
        }

        if (!created.IsSuccess)
        {
            return created;
        }

        var mapping = created.Value!;
        metrics.LinksCreated.Add(1, new("kind", mapping.IsCustom ? "alias" : "generated"), new("plan", caller.Plan.ToString()));
        await AfterCreateAsync(mapping, ct).ConfigureAwait(false);
        return mapping;
    }

    private async Task<Result<LinkMapping>> ReserveAliasAsync(string alias, string url, DateTimeOffset now,
        DateTimeOffset? expiresAt, Caller caller, CancellationToken ct)
    {
        var mapping = LinkMapping.NewActive(alias, url, now, expiresAt, caller.UserId, isCustom: true, regionOptions.Value.Name);
        if (await store.TryReserveAsync(mapping, ct).ConfigureAwait(false) == ReserveOutcome.Reserved)
        {
            return mapping;
        }

        metrics.AliasConflicts.Add(1);
        return new AppError(ErrorKind.Conflict, "alias_conflict", $"The alias '{alias}' is already taken.");
    }

    private async Task<Result<LinkMapping>> ReserveGeneratedAsync(string url, DateTimeOffset now, DateTimeOffset? expiresAt,
        Caller caller, CancellationToken ct)
    {
        for (var attempt = 0; attempt < _links.MaxGeneratedCodeAttempts; attempt++)
        {
            var id = await ids.NextAsync(ct).ConfigureAwait(false);
            var code = permutation.ToCode(id);
            if (ShortCodeRules.IsReserved(code))
            {
                metrics.ReservedSkips.Add(1);
                continue;
            }

            var mapping = LinkMapping.NewActive(code, url, now, expiresAt, caller.UserId, isCustom: false, regionOptions.Value.Name);
            var outcome = await store.TryReserveAsync(mapping, ct).ConfigureAwait(false);
            if (outcome == ReserveOutcome.Reserved)
            {
                return mapping;
            }

            // Already owned — almost always by a custom alias that happens to equal this code. Advance.
            metrics.CodeCollisions.Add(1);
            logger.LogInformation("Generated code collided with an existing key; advancing (attempt {Attempt})", attempt + 1);
        }

        return AppError.Unavailable("code_generation_exhausted", "Could not allocate a unique code; retry the request.", TimeSpan.FromSeconds(1));
    }

    private async Task AfterCreateAsync(LinkMapping mapping, CancellationToken ct)
    {
        // Warm Redis with version 1: this replaces any negative entry cached before the alias existed.
        var entry = CachedLink.From(mapping);
        try
        {
            await cache.SetIfNotOlderAsync(entry, ttl.ForRedis(entry, time.GetUtcNow())).ConfigureAwait(false);
        }
        catch (CacheUnavailableException)
        {
            // Read path falls through to the store; negative Redis entries expire within RedisNegativeTtl.
        }

        try
        {
            await invalidations.PublishAsync(new LinkInvalidation(mapping.ShortCode, mapping.Version, CachedState.Active)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Invalidation publish failed; L1 negative entries expire within LocalNegativeTtl");
        }

        try
        {
            await index.RecordCreatedAsync(mapping, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            metrics.IndexFailures.Add(1);
            logger.LogWarning(ex, "Ownership index write failed for a new link; mapping is durable and authoritative");
        }
    }

    private (DateTimeOffset? Value, AppError? Error) ResolveExpiry(CreateLinkCommand cmd, DateTimeOffset now)
    {
        if (cmd.ExpiresAt is not null && cmd.ExpiresInSeconds is not null)
        {
            return (null, AppError.Validation("invalid_expiry", "Specify either expires_at or expires_in_seconds, not both."));
        }

        DateTimeOffset expires;
        if (cmd.ExpiresAt is { } at)
        {
            expires = Truncate(at.ToUniversalTime());
        }
        else if (cmd.ExpiresInSeconds is { } secs)
        {
            if (secs <= 0 || secs > _links.MaxExpiry.TotalSeconds)
            {
                return (null, AppError.Validation("invalid_expiry", "expires_in_seconds is out of range."));
            }

            expires = now.AddSeconds(secs);
        }
        else
        {
            return (now + _links.DefaultExpiry, null);
        }

        if (expires - now < _links.MinExpiry)
        {
            return (null, AppError.Validation("invalid_expiry", $"Expiry must be at least {_links.MinExpiry.TotalSeconds:0} seconds in the future."));
        }

        if (expires - now > _links.MaxExpiry)
        {
            return (null, AppError.Validation("invalid_expiry", $"Expiry must be within {_links.MaxExpiry.TotalDays:0} days."));
        }

        return (expires, null);
    }

    private static DateTimeOffset Truncate(DateTimeOffset t) =>
        new(t.UtcTicks - t.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
}
