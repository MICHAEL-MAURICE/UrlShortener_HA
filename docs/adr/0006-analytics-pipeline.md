# ADR-0006: Analytics — Kafka stream, idempotent aggregation, HyperLogLog uniques

**Status:** accepted — amended by [ADR-0009](0009-analytics-ingest-throughput.md) (partition key is now the short code; batch size and sketch encoding changed)

## Decision
- **Capture** is minimal and non-blocking: one HMAC, IP truncation, and a `TryWrite` into a bounded channel
  (`Analytics:BufferCapacity`, 50k).
  - Overflow → the event is dropped and counted (`clicks.dropped{reason}`).
  - Above 80 % fill → events lose user-agent and referrer (`degraded=true`, counted).
  - A redirect never waits on analytics.
- **Stream**: Kafka API (Redpanda locally, MSK in production). The idempotent producer uses `acks=all`. The partition
  key is `event_id`, so a viral link spreads over all partitions. Retention is 7 days, which is the replay window.
- **Processing**: batch → drop events older than raw retention minus 1 h → enrich (country from the trusted edge
  header or the /24 prefix, device class from the UA, referrer reduced to its domain) → **one transaction**:
  `INSERT raw_clicks … ON CONFLICT (event_id) DO NOTHING RETURNING event_id`, then aggregate only the inserted rows
  → commit → commit offsets.
  - Duplicate delivery and full offset resets are therefore no-ops (tested: replay unit + integration tests, and
    `rpk group seek --to start` in the smoke test).
- **Uniques**: the visitor is `HMAC(key, client IP | user agent)` → 64 bits. Uniques use one HyperLogLog (p = 12,
  4 KiB, ~1.6 % standard error) per link per UTC day. A range estimate merges the daily sketches, a correct union
  rather than a sum of daily uniques.
  - Undercount: shared NAT plus an identical UA.
  - Overcount: IP or UA rotation.
  - The estimate is capped at total clicks.
- **Freshness**: `analytics_watermarks.processed_through` is `now` when the consumer has no lag, otherwise the
  oldest event in the batch. The stats API returns `freshness.data_through` and `lag_seconds`.
  - Target: p95 < 60 s.
  - Measured locally: 2 s.
- **Retention**: raw rows are kept 30 days (`Analytics:RawRetention`); aggregates indefinitely. Historical analytics
  survive disable, delete and archive.

## Alternatives
- **Counters in the mapping item**: rejected. It puts writes on the hottest item and gives no breakdowns.
- **Redis counters**: fast, but not durable or replayable, and need a second pipeline for breakdowns.
- **ClickHouse / Druid**: the right engine above ~100k events/s sustained, with `ReplacingMergeTree` for dedupe and
  native `uniqCombined`. Deferred: the port (`IClickSink` / `IStatsReader`) allows swapping it in. See capacity notes.
