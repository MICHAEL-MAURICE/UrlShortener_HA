# Changelog

All notable changes. Dates are UTC. Measurements quoted here are from `results/`; see
[docs/performance-report.md](docs/performance-report.md) for context and caveats.

## [2.0.0] — 2026-12-06 — Phase 2: performance, scalability and production readiness

### Fixed (defects found by load testing)
- **DynamoDB timeouts returned HTTP 500 instead of 503.** The AWS SDK surfaces client timeouts as
  `System.TimeoutException`, which `DynamoLinkStore.IsInfrastructureFailure` did not classify. Under write load this
  caused unhandled exceptions, 500s, and error-log storms. Timeouts are now `DataStoreUnavailableException` → 503
  with `Retry-After`. Regression test: `Sdk_timeouts_are_infrastructure_failures_not_500s`.
- **Retried conditional writes were misread as collisions.** When a `PutItem` timed out on the client but had
  actually succeeded, the SDK retry failed its own `attribute_not_exists` condition:
  - a generated code was treated as a collision, so an orphaned mapping was left behind (103 "collisions" in one run);
  - an alias owner would have received `409 alias taken` for the alias they had just been given.

  The store now requests `ReturnValuesOnConditionCheckFailure=ALL_OLD` (falling back to a consistent read) and
  treats an identical reservation as success. Tests: `A_retried_put_is_recognised_as_the_same_reservation`
  (unit) and `Retried_conditional_put_of_the_same_mapping_succeeds_but_a_different_one_conflicts` (integration,
  DynamoDB Local).
- **Logging could starve the thread pool.** The console logger's default queue (2,500 entries, blocking when full)
  stalled request threads during an error storm (thread-pool queue up to 89 with 5–6 threads). It now uses
  `QueueFullMode=DropWrite` with a 10,000-entry queue.
- **The rate limiter shared the redirect cache's circuit breaker and 50 ms timeout.** Write-path pressure opened
  the breaker for cache reads too (2,430 limiter timeouts in one run). The limiter now has its own pipeline
  (`Redis:RateLimiterTimeoutMs`, default 250 ms).
- **Dependency warnings were logged once per failed request.** During a mapping-store outage every L1/Redis miss
  logged a warning, which meant thousands of lines per second per replica. A CPU/lock profile of a degraded run
  attributed 48.5 % of all lock wait to `ConsoleLoggerProcessor.Enqueue`. Store-lookup and rate-limiter warnings now
  go through `LogThrottle`: one line per 5 s per replica, carrying the count of suppressed warnings. Measured with
  DynamoDB paused: 8,951 / 1,895 → 34 / 28 log lines per 70 s (2 replicas). A healthy-store A/B showed no
  throughput or latency change, so it is **not** claimed as a performance gain
  (`results/profiling/*-logthrottle-ab*`). Test: `LogThrottleTests`.
- **Creates hung during a Redis network partition.** `RedisInvalidationPublisher` called `PUBLISH` directly, without
  the 50 ms timeout and circuit breaker that every other request-path Redis call uses. With Redis unreachable, a
  create (already durable in DynamoDB) waited for the multiplexer's 5 s async timeout, so the client's 3 s timeout
  expired: 1,368 create timeouts in the chaos experiment `redis-partition`, while all 178,197 redirects succeeded.
  The publish now goes through `RedisResilience.Pipeline`; callers already treated a failed publish as best effort
  (L1 entries then expire within their TTL). Test: `InvalidationPublisherTests`. Before/after: §11 of the report.
- **The smoke-test replay step rewound the whole topic.** With millions of benchmark events in Kafka the step could
  not finish and left the worker replaying for many minutes. It now rewinds to a timestamp just before its own
  events, and waits until the consumer group is empty before seeking.

### Performance
- **Analytics ingest: sparse HyperLogLog encoding.** Sketches with ≤ 1,364 non-zero registers (roughly up to a
  thousand visitors per link-day) are stored as `(index, rank)` triples instead of 4,096 dense bytes. The read path
  accepts both encodings, so this is backward compatible. One-worker drain throughput improved by 49 % (5k links)
  and 45 % (100k links).
- **Analytics batching: 5,000 events / 1 s** (was 1,000 / 250 ms). This gave +43 % for Zipf-like traffic.
- **PostgreSQL write tuning** in compose: `shared_buffers=512MB`, `max_wal_size=4GB`, `checkpoint_timeout=15min`,
  `wal_compression=on`. This gave +3 % (5k links) and +14 % (100k links). `synchronous_commit` stays on: durability
  is unchanged. **Trade-off observed:** after an unclean host restart, PostgreSQL replayed ~3.2 GB of WAL for
  ~225 s before accepting connections (`results/chaos/*-unplanned-host-restart/`). Redirects do not depend on
  PostgreSQL; the API and analytics do. Lower `PG_MAX_WAL_SIZE` / `PG_CHECKPOINT_TIMEOUT` to trade ingest
  throughput for faster recovery.
- **Click partition key = short code** (`Kafka:KeySpread`, default 1; was `event_id`). Keying by `event_id` made
  every worker update every link's aggregate rows, so workers blocked on row locks and adding workers did not help
  (1→4 workers: 9.9k → 9.7k events/s). With short-code keys: 1 worker 16.3k, 4 workers 19.3k events/s, at which
  point PostgreSQL saturates.
- **Redirect hot path:**
  - in-process L1 is checked before hot-key accounting, so a hit no longer pays for a `ConcurrentDictionary`
    update that contends under viral traffic;
  - metric tags are pre-built, so requests no longer allocate for enum-to-string conversions.
- **Analytics stage timing:** new `urlshortener.analytics.stage.duration{stage}` histogram (raw insert, hourly,
  dimensions, uniques, commit). It identified the per-dimension rollup as the largest stage.

### Rejected after measurement
- A lock-free (unbounded + counter) click buffer in `KafkaClickPublisher`. The profile showed the bounded channel
  was not a contention point (the lock wait was in logging), so the change was reverted before release.
- `fillfactor=70` on aggregate tables. The HOT-update ratio was already ~95 %, and the measured change was within
  noise. Reverted; kept for the record in `results/analytics/rejected-experiments/`.
- Batch 2,000 / 500 ms (worse than 5,000 / 1 s for both 5k and 100k links).
- Deferring the L1 clear on Redis reconnect until the Redis breaker closes (2026-12-07, host C). It worked as
  written: clears happened 2.4–4.6 s after reconnect. But 503s in the 10 s after reconnect were 0–792 with it,
  against 0–260 without (3 runs each), and the largest burst came before the deferred clear. Reverted
  (performance-report §11.4).

### Added — benchmarking
- `tools/UrlShortener.LoadTest` rewritten:
  - **open loop** (arrival rate, coordinated-omission-corrected latency from the intended send time) and closed loop;
  - stages and ramps, warm-up excluded from statistics, pre-warm;
  - Zipf, uniform and viral key choice;
  - log-linear histograms (≤ 0.1 % error) with CSV export, per-second timeline;
  - pass/fail thresholds (exit code 2), run ids;
  - `seed` (bulk DynamoDB datasets), `produce` (synthetic click backlog), `merge` (distributed generators);
  - pre-built URIs and visitor headers, pre-sized thread pool.
- `tools/k6/redirect.js`: k6 constant-arrival-rate cross-check.
- `scripts/bench/`:
  - experiment scripts: `calibrate`, `baseline`, `stress`, `caching`, `analytics`, `scaling`, `spike`, `soak`,
    `chaos`, `distributed`;
  - helpers and profiles: `prereqs`, `cleanup`, `run` (laptop/quick/full);
  - analysis: `collect.py` (Prometheus window metrics), `summarize.py`, `report.py` (charts + chart data),
    `spike_recovery.py`, `soak_analysis.py`, `chaos_analysis.py`, `probe_lifecycle.py`, `container_exporter.py`;
  - `scripts/bench.ps1` (Windows, not executed here);
  - `profile.sh` + `profile_analysis.py` (dotnet-trace CPU/lock profile of a replica under load, with Monitor-wait
    attribution);
  - `analytics_correctness.sh`: SIGKILLs workers mid-drain, replays every event, and verifies exact counts and
    unchanged HyperLogLog sketches;
  - `campaign.sh`: runs the remaining experiment set in sequence.
- Unit tests for the tool's math (histogram accuracy, merge, rate-profile integrals, key-choice distribution) and
  for the phase-2 fixes. Total: 115 unit, 28 integration.

### Added — infrastructure and observability
- **HAProxy** (`lb`) in front of the redirect and API replicas, with Docker DNS service discovery: replica counts
  are variables (`REDIRECT_REPLICAS`, `API_REPLICAS`, `WORKER_REPLICAS`). Health checks use liveness, matching ALB
  fail-open semantics. Stats on :8404.
- **Monitoring profile** (`--profile monitoring`):
  - Prometheus with DNS discovery of every replica;
  - Grafana with a provisioned 42-panel dashboard, generated by
    `deploy/monitoring/grafana/generate_dashboards.py`;
  - Redis and PostgreSQL exporters, node-exporter;
  - `container-exporter` for per-container CPU and memory (cAdvisor could not see containers on this Docker setup).
- `deploy/compose/bench.yml` (CPU pinning via cpusets) and `deploy/compose/laptop.yml` (low-resource profile).
- Runtime knobs in compose: `DOTNET_GC_SERVER` and `DOTNET_TP_SPIN_LIMIT`. The defaults equal .NET's own;
  `scripts/bench/runtime_tuning.sh` measures the alternatives.
- Configurable switches:
  - telemetry: `TRACE_SAMPLE_RATIO`, `OTEL_ENDPOINT`;
  - caches: `CACHE_LOCAL_ENABLED`, `CACHE_REDIS_ENABLED`, `CACHE_EDGE_MAX_TTL`; the new `Cache:RedisEnabled`
    option makes the Redis switch possible;
  - analytics and storage: Kafka batch settings, key spread, PostgreSQL write settings.
- Terraform:
  - `enable_secondary_region` toggle, for single-region deployments;
  - regional resources derived from one `local.regions` map.

### Added — 2026-12-07 follow-up
- Redirect scaling to **16 replicas** (fixed and expansion), measured as a complete 1/2/4/8/16 series on the host
  the VM was restarted onto. That host is slower per core (generator calibration and an 8-replica control step,
  performance-report §7.5). It is reported as a separate series and never mixed with the earlier host's numbers.
  Result: 5k → 4k → 2k → 2k → 1k rps; 16 idle replicas use 1.93 of 2 cores.
- 60-minute soak at 5,000 rps on that host (performance-report §10.2): PASS. 18.0 M requests, 0 false 404s, 0.010 % 503,
  p95 28.2 ms, no latency drift, no memory growth after warm-up. Analytics kept pace with a standing ~100k-event
  (~20 s) backlog, so 5,000 rps is at the limit on the slower host. It started with an inherited 1.8 M-event backlog
  (from the scaling series, which stops the worker), which was drained by minute ~9.
- False-404 recount over every phase-2 load run against the system: 321 runs, ≈ 71 M requests, 0 false 404s.
- `report.py` draws one line per scaling series, labelled by host CPU.
- `results/datasets/archive-20261206/`: the dataset files used by every earlier run, preserved before the re-seed.

### Changed — 2026-12-07 afternoon (third host, "host C")
- **Click producer rides out Kafka outages of a few minutes** (ADR-0011, performance-report §11.5).
  - `Kafka:MessageTimeoutMs` 30 s → **300 s**.
  - New `Kafka:QueueBufferingMaxMessages` (200,000, previously hard-coded) and `Kafka:QueueBufferingMaxKbytes`
    (65,536). Overflow is counted as `clicks.dropped{reason=producer_queue_full}`.
  - Measured before/after on the same host at 2,000 rps (exact database reconciliation): a 30 s outage lost
    21,405 → **0** clicks; a 120 s outage 194,766 → **0**.
  - A 240 s outage lost 92,394 clicks once the per-replica 200k queue was full; the drop counter matched exactly.
  - Cost: ~0.7–0.9 KB of memory per buffered click, ≤ ~175 MB per process at the cap.
  - Test: `KafkaProducerOptionsTests`. Total: 116 unit tests.
- `scripts/bench/chaos_compare.py`: before/after table per chaos campaign (phase availability, 5xx after recovery,
  click accounting).
- Host-C generator calibration (`results/calibration/20261207T151944Z-cpuset3/`). The first attempt is marked
  INVALID: the stack was not running yet.

### Changed
- ADR-0010: every request-path dependency call has its own deadline (follows the Redis-partition fix).
- Click topic default partitions: 12 (`CLICK_PARTITIONS`). Existing topics are extended by `analytics.sh`.
- The edge emulator now reaches origins through the load balancer (`lb:8081`, `lb:8091`).
- Host port 8081 is now HAProxy, the redirect tier. The old direct ports 8081–8082 to individual replicas are gone.
- Historical phase-1 results moved, unmodified, to `results/historical/2026-11-18-phase1/` (with SHA-256 sums).

### Breaking changes
- Local port layout (see above): `localhost:8082` no longer exists.
- Partition-key strategy changed (`event_id` → short code). Consumers are unaffected, and Kafka ordering was never
  relied upon.

### Known limitations and technical debt
- Every measurement comes from **one 4-vCPU VM** (load generator, observers and the system under test share it).
  No multi-machine, Kubernetes or cloud environment was available or authorized. Distributed (SSH) load generation
  and all AWS behavior remain unexecuted.
- DynamoDB Local (a single JVM with SQLite) bounds uncached reads and writes, at ~700 items/s bulk and a few hundred
  conditional puts/s. It is not representative of DynamoDB.
- Reporting-store sharding is still not implemented: a single PostgreSQL instance caps analytics at ~19k events/s
  here.
- Chaos finding left unchanged (performance-report §11.4, ADR-0010): the L1 flush on Redis reconnect coincides with
  a ~2 s burst of 503s from DynamoDB Local; the one alternative tried did not help.
- Kafka outages longer than the producer buffer (~200 s at ~1k clicks/s per process) still lose clicks. The loss is
  counted exactly (ADR-0011). A process crash loses what is buffered.
- Terraform has not been validated (`terraform` CLI download was not permitted; no provider registry access).
