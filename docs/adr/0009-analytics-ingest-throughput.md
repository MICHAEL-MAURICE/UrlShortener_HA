# ADR-0009: Analytics ingest — short-code partition keys, larger batches, sparse HyperLogLog

**Status:** accepted (phase 2). Amends ADR-0006, whose `event_id` partition key is superseded.

## Context (measured; see results/analytics/)
With redirect traffic at 15–18k rps the Kafka backlog grew from 88k to 2.06M events in ~10 minutes. The single
worker persisted only 5–6k events/s, and PostgreSQL was the largest CPU consumer on the system-under-test cores. A
one-worker drain of a synthetic backlog measured 6.2k events/s (5k distinct links) and 5.7k (100k links). Per-stage
timing (new metric) showed every batch rewrote a dense 4 KB HyperLogLog sketch per (link, day), even for links with
a handful of visitors. The per-dimension rollup was the largest remaining stage.

Adding workers did not help (1→4 workers: 9.9k → 9.7k events/s). `pg_stat_activity` showed sessions waiting on
row locks (`transactionid`). Keying events by `event_id` spread every link over every partition, so every worker
updated every link's aggregate rows.

## Decision
1. **Sparse HLL encoding** for sketches with ≤ 1,364 non-zero registers. Dense sketches (4,096 bytes) are still
   read, so the change is backward compatible. Measured: +49 % (5k links) and +45 % (100k links).
2. **Batches of 5,000 events / 1 s** (from 1,000 / 250 ms): +43 % for Zipf-like traffic; −9 % for uniform 100k
   links before the PostgreSQL tuning, and better than 2,000 / 500 ms after it. Freshness cost ≤ ~1 s.
3. **PostgreSQL write tuning** (larger `shared_buffers` and `max_wal_size`, longer checkpoints, WAL compression;
   `synchronous_commit` unchanged): +3 % / +14 %.
4. **Partition key = short code** (`Kafka:KeySpread=1`). Each link's aggregate rows are written by one worker.
   Measured with 20k links, 300k events:

   | Workers | `event_id` key | `short_code` key | `short_code` spread over 4 |
   |---|---|---|---|
   | 1 | 9.9k events/s | **16.3k** | 12.0k |
   | 2 | 10.4k | **17.8k** | 14.0k |
   | 4 | 9.7k | **19.3k** | 13.4k |
   | 8 | — (row-lock contention) | **15.5k** | 11.5k |

   At ~19k events/s the single PostgreSQL instance on shared cores is saturated: more workers add contention, not
   throughput.

## Trade-offs
- A viral link's events now land on one partition, so one consumer handles them. Batching collapses them into one
  upsert per batch, but the raw-row insert is still per event. Mitigation: set `KeySpread` to N > 1 for production
  traffic shapes where one partition's lag alarms. The value is configurable and the trade-off is measured above.
- Every count stayed exact in every run (raw rows = produced = sum of hourly aggregates). Idempotency is unchanged.

## Rejected
- `fillfactor = 70` on aggregate tables: the HOT-update ratio was already ~95 %, and the change was within noise.
