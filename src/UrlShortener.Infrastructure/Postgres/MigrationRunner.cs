using Dapper;
using Npgsql;

namespace UrlShortener.Infrastructure.Postgres;

/// <summary>Applies embedded SQL migrations once, in name order, under an advisory lock.</summary>
public static class MigrationRunner
{
    public static async Task<IReadOnlyList<string>> RunAsync(NpgsqlDataSource ds, CancellationToken ct)
    {
        var applied = new List<string>();
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync("SELECT pg_advisory_lock(73201)").ConfigureAwait(false);
        try
        {
            await conn.ExecuteAsync("CREATE TABLE IF NOT EXISTS schema_migrations (version text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())").ConfigureAwait(false);
            var done = (await conn.QueryAsync<string>("SELECT version FROM schema_migrations").ConfigureAwait(false)).ToHashSet();
            var asm = typeof(MigrationRunner).Assembly;
            foreach (var name in asm.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order())
            {
                var version = name.Split('.')[^2];
                if (done.Contains(version))
                {
                    continue;
                }

                await using var stream = asm.GetManifestResourceStream(name)!;
                var sql = await new StreamReader(stream).ReadToEndAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                await conn.ExecuteAsync(sql, transaction: tx).ConfigureAwait(false);
                await conn.ExecuteAsync("INSERT INTO schema_migrations(version) VALUES (@version)", new { version }, tx).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                applied.Add(version);
            }
        }
        finally
        {
            await conn.ExecuteAsync("SELECT pg_advisory_unlock(73201)").ConfigureAwait(false);
        }

        return applied;
    }
}
