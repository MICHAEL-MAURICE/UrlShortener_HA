using Dapper;
using Npgsql;
using UrlShortener.Domain.Codes;

namespace UrlShortener.Infrastructure.Postgres;

/// <summary>Idempotent reference data and (optionally) demo accounts for local runs.</summary>
public static class DemoSeeder
{
    public static readonly (string Id, string Name, string Plan, bool Admin, string ApiKey, int? QuotaOverride)[] DemoUsers =
    [
        ("user_alice", "Alice (registered)", "registered", false, "dev-key-alice", null),
        ("user_bob", "Bob (registered)", "registered", false, "dev-key-bob", null),
        ("user_premium", "Pat (premium)", "premium", false, "dev-key-premium", null),
        ("user_admin", "Trust & Safety", "registered", true, "dev-key-admin", null),
        ("user_loadtest", "Load generator", "premium", false, "dev-key-loadtest", 10_000_000), // per-user quota override
    ];

    public static async Task SeedReferenceDataAsync(NpgsqlDataSource ds, int regionSlot, string regionName, string[] blockedDomains, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("""
            INSERT INTO plans (name, description) VALUES
              ('anonymous', 'No account; quota per client IP'),
              ('registered', 'Free account'),
              ('premium', 'Paid account')
            ON CONFLICT (name) DO NOTHING
            """).ConfigureAwait(false);

        // Every slot exists; only the region's own slot is used by its hosts. epoch starts at 1 = initial lease epoch.
        for (var slot = 0; slot < IdSpace.RegionSlots; slot++)
        {
            await conn.ExecuteAsync("""
                INSERT INTO id_allocator (slot, region, slot_start, slot_end, next_id, epoch)
                VALUES (@slot, @region, @start, @end, @start, 1)
                ON CONFLICT (slot) DO NOTHING
                """, new
            {
                slot,
                region = slot == regionSlot ? regionName : $"unassigned-{slot}",
                start = (long)IdSpace.SlotStart(slot),
                end = (long)IdSpace.SlotEnd(slot),
            }).ConfigureAwait(false);
        }

        foreach (var d in blockedDomains)
        {
            await conn.ExecuteAsync("INSERT INTO blocked_domains (domain, reason) VALUES (@d, 'seed') ON CONFLICT DO NOTHING", new { d }).ConfigureAwait(false);
        }
    }

    public static async Task SeedDemoUsersAsync(NpgsqlDataSource ds, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        foreach (var u in DemoUsers)
        {
            await conn.ExecuteAsync("""
                INSERT INTO users (id, display_name, plan, is_admin, api_key_hash, quota_override_per_hour)
                VALUES (@Id, @Name, @Plan, @Admin, @Hash, @QuotaOverride)
                ON CONFLICT (id) DO UPDATE SET plan = EXCLUDED.plan, is_admin = EXCLUDED.is_admin, api_key_hash = EXCLUDED.api_key_hash,
                    quota_override_per_hour = EXCLUDED.quota_override_per_hour
                """, new { u.Id, u.Name, u.Plan, u.Admin, Hash = PgAccountDirectory.HashKey(u.ApiKey), u.QuotaOverride }).ConfigureAwait(false);
        }
    }
}
