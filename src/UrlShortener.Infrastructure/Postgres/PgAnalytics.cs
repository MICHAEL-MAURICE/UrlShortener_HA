using Npgsql;
using NpgsqlTypes;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Analytics;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Analytics;

namespace UrlShortener.Infrastructure.Postgres;

/// <summary>
/// Idempotent reporting-store writer. In ONE transaction:
///  1. INSERT raw rows ... ON CONFLICT (event_id) DO NOTHING RETURNING event_id — the dedupe step.
///  2. Aggregate only the rows that were actually inserted (hourly counts, daily dimensions, HLL).
/// A replayed or duplicated event therefore contributes nothing. Offsets are committed to the stream
/// only after this transaction commits (at-least-once delivery + idempotent apply = exactly-once counts
/// within the raw retention window).
/// </summary>
internal sealed class PgClickSink(NpgsqlDataSource ds, AppMetrics metrics) : IClickSink
{
    private void Stage(string name, System.Diagnostics.Stopwatch sw)
    {
        metrics.AnalyticsStageDuration.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("stage", name));
        sw.Restart();
    }

    public async Task<SinkResult> StoreAsync(IReadOnlyList<EnrichedClick> batch, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        Stage("open", sw);

        var inserted = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO raw_clicks (event_id, short_code, occurred_at, country, device, referrer, visitor_hash, source)
            SELECT * FROM unnest(@ids, @codes, @ts, @countries, @devices, @refs, @hashes, @sources)
            ON CONFLICT (event_id) DO NOTHING
            RETURNING event_id
            """, conn, tx))
        {
            cmd.Parameters.Add(Arr("ids", NpgsqlDbType.Text, batch.Select(b => b.EventId)));
            cmd.Parameters.Add(Arr("codes", NpgsqlDbType.Text, batch.Select(b => b.ShortCode)));
            cmd.Parameters.Add(Arr("ts", NpgsqlDbType.TimestampTz, batch.Select(b => b.OccurredAt.UtcDateTime)));
            cmd.Parameters.Add(Arr("countries", NpgsqlDbType.Text, batch.Select(b => b.Country)));
            cmd.Parameters.Add(Arr("devices", NpgsqlDbType.Text, batch.Select(b => b.Device)));
            cmd.Parameters.Add(Arr("refs", NpgsqlDbType.Text, batch.Select(b => b.Referrer)));
            cmd.Parameters.Add(Arr("hashes", NpgsqlDbType.Bigint, batch.Select(b => unchecked((long)b.VisitorHash))));
            cmd.Parameters.Add(Arr("sources", NpgsqlDbType.Text, batch.Select(b => b.Source)));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                inserted.Add(reader.GetString(0));
            }
        }

        Stage("raw_insert", sw);
        var fresh = batch.Where(b => inserted.Contains(b.EventId)).ToList();
        if (fresh.Count > 0)
        {
            await UpsertHourlyAsync(conn, tx, fresh, ct).ConfigureAwait(false);
            Stage("hourly", sw);
            await UpsertDimensionsAsync(conn, tx, fresh, ct).ConfigureAwait(false);
            Stage("dimensions", sw);
            await MergeUniquesAsync(conn, tx, fresh, ct).ConfigureAwait(false);
            Stage("uniques", sw);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        Stage("commit", sw);
        return new SinkResult(fresh.Count, batch.Count - fresh.Count);
    }

    private static async Task UpsertHourlyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, List<EnrichedClick> clicks, CancellationToken ct)
    {
        var groups = clicks.GroupBy(c => (c.ShortCode, Hour: HourStart(c.OccurredAt))).OrderBy(g => g.Key.ShortCode).ThenBy(g => g.Key.Hour).ToList();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO click_hourly (short_code, bucket_start, clicks)
            SELECT * FROM unnest(@codes, @buckets, @counts)
            ON CONFLICT (short_code, bucket_start) DO UPDATE SET clicks = click_hourly.clicks + EXCLUDED.clicks
            """, conn, tx);
        cmd.Parameters.Add(Arr("codes", NpgsqlDbType.Text, groups.Select(g => g.Key.ShortCode)));
        cmd.Parameters.Add(Arr("buckets", NpgsqlDbType.TimestampTz, groups.Select(g => g.Key.Hour)));
        cmd.Parameters.Add(Arr("counts", NpgsqlDbType.Bigint, groups.Select(g => (long)g.Count())));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertDimensionsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, List<EnrichedClick> clicks, CancellationToken ct)
    {
        var rows = clicks.SelectMany(c => new[]
            {
                (c.ShortCode, Day: Day(c.OccurredAt), Dim: "country", Value: c.Country),
                (c.ShortCode, Day: Day(c.OccurredAt), Dim: "device", Value: c.Device),
                (c.ShortCode, Day: Day(c.OccurredAt), Dim: "referrer", Value: c.Referrer),
            })
            .GroupBy(r => r)
            .OrderBy(g => g.Key.ShortCode).ThenBy(g => g.Key.Day).ThenBy(g => g.Key.Dim).ThenBy(g => g.Key.Value, StringComparer.Ordinal)
            .ToList();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO click_daily_dim (short_code, day, dim, value, clicks)
            SELECT * FROM unnest(@codes, @days, @dims, @values, @counts)
            ON CONFLICT (short_code, day, dim, value) DO UPDATE SET clicks = click_daily_dim.clicks + EXCLUDED.clicks
            """, conn, tx);
        cmd.Parameters.Add(Arr("codes", NpgsqlDbType.Text, rows.Select(g => g.Key.ShortCode)));
        cmd.Parameters.Add(Arr("days", NpgsqlDbType.Date, rows.Select(g => g.Key.Day)));
        cmd.Parameters.Add(Arr("dims", NpgsqlDbType.Text, rows.Select(g => g.Key.Dim)));
        cmd.Parameters.Add(Arr("values", NpgsqlDbType.Text, rows.Select(g => g.Key.Value)));
        cmd.Parameters.Add(Arr("counts", NpgsqlDbType.Bigint, rows.Select(g => (long)g.Count())));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task MergeUniquesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, List<EnrichedClick> clicks, CancellationToken ct)
    {
        var groups = clicks.GroupBy(c => (c.ShortCode, Day: Day(c.OccurredAt)))
            .OrderBy(g => g.Key.ShortCode).ThenBy(g => g.Key.Day).ToList();
        var existing = new Dictionary<(string, DateOnly), byte[]>();
        await using (var select = new NpgsqlCommand("""
            SELECT u.short_code, u.day, u.sketch FROM click_daily_unique u
              JOIN unnest(@codes, @days) AS k(short_code, day) ON u.short_code = k.short_code AND u.day = k.day
            ORDER BY u.short_code, u.day
            FOR UPDATE OF u
            """, conn, tx))
        {
            select.Parameters.Add(Arr("codes", NpgsqlDbType.Text, groups.Select(g => g.Key.ShortCode)));
            select.Parameters.Add(Arr("days", NpgsqlDbType.Date, groups.Select(g => g.Key.Day)));
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existing[(reader.GetString(0), reader.GetFieldValue<DateOnly>(1))] = reader.GetFieldValue<byte[]>(2);
            }
        }

        var sketches = new List<byte[]>(groups.Count);
        foreach (var g in groups)
        {
            var hll = HyperLogLog.FromBytes(existing.GetValueOrDefault(g.Key));
            foreach (var c in g)
            {
                hll.Add(c.VisitorHash);
            }

            sketches.Add(hll.ToBytes());
        }

        await using var upsert = new NpgsqlCommand("""
            INSERT INTO click_daily_unique (short_code, day, sketch)
            SELECT * FROM unnest(@codes, @days, @sketches)
            ON CONFLICT (short_code, day) DO UPDATE SET sketch = EXCLUDED.sketch
            """, conn, tx);
        upsert.Parameters.Add(Arr("codes", NpgsqlDbType.Text, groups.Select(g => g.Key.ShortCode)));
        upsert.Parameters.Add(Arr("days", NpgsqlDbType.Date, groups.Select(g => g.Key.Day)));
        upsert.Parameters.Add(new NpgsqlParameter("sketches", NpgsqlDbType.Array | NpgsqlDbType.Bytea) { Value = sketches.ToArray() });
        await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static DateTime HourStart(DateTimeOffset t)
    {
        var u = t.UtcDateTime;
        return new DateTime(u.Year, u.Month, u.Day, u.Hour, 0, 0, DateTimeKind.Utc);
    }

    internal static DateOnly Day(DateTimeOffset t) => DateOnly.FromDateTime(t.UtcDateTime);

    internal static NpgsqlParameter Arr<T>(string name, NpgsqlDbType type, IEnumerable<T> values) =>
        new(name, NpgsqlDbType.Array | type) { Value = values.ToArray() };
}

internal sealed class PgStatsReader(NpgsqlDataSource ds) : IStatsReader
{
    public async Task<LinkStats> ReadAsync(string code, DateOnly from, DateOnly to, StatsGranularity granularity, int topN, CancellationToken ct)
    {
        var fromTs = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toTs = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);

        var hourly = new Dictionary<DateTime, long>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT bucket_start, clicks FROM click_hourly WHERE short_code = @c AND bucket_start >= @f AND bucket_start < @t", conn))
        {
            cmd.Parameters.AddWithValue("c", code);
            cmd.Parameters.AddWithValue("f", fromTs);
            cmd.Parameters.AddWithValue("t", toTs);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                hourly[DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc)] = r.GetInt64(1);
            }
        }

        var series = new List<SeriesPoint>();
        var step = granularity == StatsGranularity.Hour ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1);
        for (var t = fromTs; t < toTs; t += step)
        {
            long sum = 0;
            for (var h = t; h < t + step; h = h.AddHours(1))
            {
                sum += hourly.GetValueOrDefault(h);
            }

            series.Add(new SeriesPoint(new DateTimeOffset(t), sum));
        }

        var dims = new Dictionary<string, List<Bucket>>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT dim, value, SUM(clicks)::bigint FROM click_daily_dim
             WHERE short_code = @c AND day BETWEEN @f AND @t GROUP BY dim, value
            """, conn))
        {
            cmd.Parameters.AddWithValue("c", code);
            cmd.Parameters.AddWithValue("f", from);
            cmd.Parameters.AddWithValue("t", to);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var dim = r.GetString(0);
                if (!dims.TryGetValue(dim, out var list))
                {
                    dims[dim] = list = [];
                }

                list.Add(new Bucket(r.GetString(1), r.GetInt64(2)));
            }
        }

        var hll = new HyperLogLog();
        await using (var cmd = new NpgsqlCommand("SELECT sketch FROM click_daily_unique WHERE short_code = @c AND day BETWEEN @f AND @t", conn))
        {
            cmd.Parameters.AddWithValue("c", code);
            cmd.Parameters.AddWithValue("f", from);
            cmd.Parameters.AddWithValue("t", to);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                hll.Merge(HyperLogLog.FromBytes(r.GetFieldValue<byte[]>(0)));
            }
        }

        DateTimeOffset? dataThrough = null;
        await using (var cmd = new NpgsqlCommand(
            "SELECT min(processed_through) FROM analytics_watermarks WHERE updated_at > now() - interval '5 minutes'", conn))
        {
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is DateTime dt)
            {
                dataThrough = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            }
        }

        var total = hourly.Values.Sum();
        var unique = total == 0 ? 0 : Math.Min(hll.Estimate(), total); // an estimate can never exceed the exact total
        return new LinkStats(code, from, to, granularity, total, unique,
            Top(dims.GetValueOrDefault("country"), topN), Top(dims.GetValueOrDefault("device"), topN),
            Top(dims.GetValueOrDefault("referrer"), topN), series, dataThrough);
    }

    private static IReadOnlyList<Bucket> Top(List<Bucket>? buckets, int n)
    {
        if (buckets is null)
        {
            return [];
        }

        var sorted = buckets.OrderByDescending(b => b.Clicks).ThenBy(b => b.Key, StringComparer.Ordinal).ToList();
        if (sorted.Count <= n)
        {
            return sorted;
        }

        var head = sorted.Take(n).ToList();
        head.Add(new Bucket("(other)", sorted.Skip(n).Sum(b => b.Clicks)));
        return head;
    }
}

/// <summary>Freshness watermark per consumer partition, and raw-click retention.</summary>
public sealed class PgAnalyticsMaintenance(NpgsqlDataSource ds)
{
    public async Task UpdateWatermarkAsync(string consumer, DateTimeOffset processedThrough, CancellationToken ct)
    {
        await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO analytics_watermarks (consumer, processed_through, updated_at) VALUES (@c, @p, now())
            ON CONFLICT (consumer) DO UPDATE SET processed_through = GREATEST(analytics_watermarks.processed_through, EXCLUDED.processed_through), updated_at = now()
            """, conn);
        cmd.Parameters.AddWithValue("c", consumer);
        cmd.Parameters.AddWithValue("p", processedThrough.UtcDateTime);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Deletes raw clicks older than the cutoff in bounded batches. Aggregates are kept.</summary>
    public async Task<long> PurgeRawAsync(DateTimeOffset cutoff, int batchSize, CancellationToken ct)
    {
        long total = 0;
        while (!ct.IsCancellationRequested)
        {
            await using var conn = await ds.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("""
                DELETE FROM raw_clicks WHERE event_id IN (SELECT event_id FROM raw_clicks WHERE occurred_at < @cutoff LIMIT @n)
                """, conn);
            cmd.Parameters.AddWithValue("cutoff", cutoff.UtcDateTime);
            cmd.Parameters.AddWithValue("n", batchSize);
            var n = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            total += n;
            if (n < batchSize)
            {
                break;
            }
        }

        return total;
    }
}
