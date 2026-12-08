using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using UrlShortener.Application.Abstractions;
using UrlShortener.Domain.Accounts;
using UrlShortener.Domain.Links;

namespace UrlShortener.Infrastructure.Postgres;

internal sealed class PgLinkIndex(NpgsqlDataSource ds) : ILinkIndex
{
    public async Task RecordCreatedAsync(LinkMapping m, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("""
            INSERT INTO links (short_code, user_id, is_custom, status, created_at, expires_at, status_changed_at)
            VALUES (@ShortCode, @UserId, @IsCustom, @Status, @CreatedAt, @ExpiresAt, @CreatedAt)
            ON CONFLICT (short_code) DO NOTHING
            """, new { m.ShortCode, m.UserId, m.IsCustom, Status = m.Status.ToString(), CreatedAt = m.CreatedAt.UtcDateTime, ExpiresAt = m.ExpiresAt?.UtcDateTime }).ConfigureAwait(false);
    }

    public async Task RecordStatusAsync(string code, LinkStatus status, DateTimeOffset at, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("UPDATE links SET status = @s, status_changed_at = @at WHERE short_code = @code",
            new { s = status.ToString(), at = at.UtcDateTime, code }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> FindArchiveCandidatesAsync(DateTimeOffset inactiveBefore, int limit, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<string>("""
            (SELECT short_code FROM links WHERE status IN ('Disabled','Deleted') AND status_changed_at < @cutoff LIMIT @limit)
            UNION ALL
            (SELECT short_code FROM links WHERE status = 'Active' AND expires_at < @cutoff LIMIT @limit)
            """, new { cutoff = inactiveBefore.UtcDateTime, limit }).ConfigureAwait(false);
        return rows.Take(limit).ToList();
    }
}

internal sealed class PgLinkArchive(NpgsqlDataSource ds) : ILinkArchive
{
    public async Task StoreAsync(LinkMapping m, DateTimeOffset archivedAt, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("""
            INSERT INTO link_archive (short_code, long_url, user_id, created_at, expires_at, final_status, archived_at)
            VALUES (@ShortCode, @LongUrl, @UserId, @CreatedAt, @ExpiresAt, @Status, @ArchivedAt)
            ON CONFLICT (short_code) DO NOTHING
            """, new { m.ShortCode, LongUrl = m.LongUrl ?? "", m.UserId, CreatedAt = m.CreatedAt.UtcDateTime, ExpiresAt = m.ExpiresAt?.UtcDateTime,
                Status = m.Status.ToString(), ArchivedAt = archivedAt.UtcDateTime }).ConfigureAwait(false);
    }
}

internal sealed class PgAbuseReportStore(NpgsqlDataSource ds) : IAbuseReportStore
{
    public async Task<long> AddAsync(AbuseReport r, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await conn.ExecuteScalarAsync<long>("""
            INSERT INTO abuse_reports (short_code, reason, details, reporter_user_id, reporter_ip_hash, created_at)
            VALUES (@ShortCode, @Reason, @Details, @ReporterUserId, @ReporterIpHash, @CreatedAt) RETURNING id
            """, new { r.ShortCode, r.Reason, r.Details, r.ReporterUserId, r.ReporterIpHash, CreatedAt = r.CreatedAt.UtcDateTime }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AbuseReport>> ListOpenAsync(int limit, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<ReportRow>("""
            SELECT id AS Id, short_code AS ShortCode, reason AS Reason, details AS Details, reporter_user_id AS ReporterUserId,
                   reporter_ip_hash AS ReporterIpHash, created_at AS CreatedAt, status AS Status
              FROM abuse_reports WHERE status = 'open' ORDER BY created_at LIMIT @limit
            """, new { limit }).ConfigureAwait(false);
        return rows.Select(r => new AbuseReport(r.ShortCode, r.Reason, r.Details, r.ReporterUserId, r.ReporterIpHash,
            new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)), r.Id, r.Status)).ToList();
    }

    private sealed class ReportRow
    {
        public long Id { get; set; }
        public string ShortCode { get; set; } = "";
        public string Reason { get; set; } = "";
        public string? Details { get; set; }
        public string? ReporterUserId { get; set; }
        public string ReporterIpHash { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string Status { get; set; } = "";
    }

    public async Task ResolveForCodeAsync(string code, string resolution, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("UPDATE abuse_reports SET status = 'resolved', resolved_at = now(), resolution = @resolution WHERE short_code = @code AND status = 'open'",
            new { code, resolution }).ConfigureAwait(false);
    }
}

public sealed class AbuseOptions
{
    public const string Section = "Abuse";

    /// <summary>Static blocklist merged with the blocked_domains table.</summary>
    public string[] BlockedDomains { get; set; } = [];

    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>Config + SQL blocklist, refreshed periodically. On refresh failure the last known set is kept.</summary>
internal sealed class PgBlockedDomainProvider(NpgsqlDataSource ds, IOptions<AbuseOptions> options, TimeProvider time, ILogger<PgBlockedDomainProvider> logger) : IBlockedDomainProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlySet<string>? _set;
    private DateTimeOffset _loadedAt;

    public async ValueTask<IReadOnlySet<string>> GetAsync(CancellationToken ct)
    {
        if (_set is not null && time.GetUtcNow() - _loadedAt < options.Value.RefreshInterval)
        {
            return _set;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_set is not null && time.GetUtcNow() - _loadedAt < options.Value.RefreshInterval)
            {
                return _set;
            }

            var set = new HashSet<string>(options.Value.BlockedDomains.Select(d => d.Trim().ToLowerInvariant()), StringComparer.Ordinal);
            try
            {
                await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
                foreach (var d in await conn.QueryAsync<string>("SELECT domain FROM blocked_domains").ConfigureAwait(false))
                {
                    set.Add(d.ToLowerInvariant());
                }
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning("Blocklist refresh failed ({Error}); keeping last known list", ex.GetType().Name);
                if (_set is not null)
                {
                    _loadedAt = time.GetUtcNow();
                    return _set;
                }
            }

            _set = set;
            _loadedAt = time.GetUtcNow();
            return set;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed record Account(string Id, string DisplayName, PlanTier Plan, bool IsAdmin, int? QuotaOverridePerHour);

/// <summary>API-key lookup (SHA-256 of the key). Results cached briefly to keep SQL off the hot path.</summary>
public sealed class PgAccountDirectory(NpgsqlDataSource ds, IMemoryCache cache)
{
    public async Task<Account?> FindByApiKeyAsync(string apiKey, CancellationToken ct)
    {
        var hash = HashKey(apiKey);
        if (cache.TryGetValue(hash, out Account? cached))
        {
            return cached;
        }

        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        var r = await conn.QuerySingleOrDefaultAsync<UserRow>("""
            SELECT id AS Id, display_name AS DisplayName, plan AS Plan, is_admin AS IsAdmin, quota_override_per_hour AS QuotaOverride
              FROM users WHERE api_key_hash = @hash AND disabled_at IS NULL
            """, new { hash }).ConfigureAwait(false);
        var account = r is not null
            ? new Account(r.Id, r.DisplayName, Enum.Parse<PlanTier>(r.Plan, ignoreCase: true), r.IsAdmin, r.QuotaOverride)
            : null;
        cache.Set(hash, account, account is null ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(60));
        return account;
    }

    private sealed class UserRow
    {
        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Plan { get; set; } = "";
        public bool IsAdmin { get; set; }
        public int? QuotaOverride { get; set; }
    }

    public static string HashKey(string apiKey) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));
}
