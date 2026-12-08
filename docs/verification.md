# Verification — commands, actual results, limits

## Follow-up verification 2 (2026-12-07, host C, `results/verification/20261207T161952Z-hostC/`)

After the Kafka producer change (ADR-0011) and the reverted L1 experiment, on the final images:

| Check | Result |
|---|---|
| Build (Release, warnings as errors) | ✅ 0 warnings, 0 errors |
| Unit tests | ✅ **116 passed**, 0 failed (`unit.trx`) |
| Integration tests (real Redis, DynamoDB Local, PostgreSQL, Redpanda; running compose stack, not fresh volumes) | ✅ **28 passed**, 0 failed (`integration.trx`) |
| Smoke test through the edge | ✅ **56 passed, 0 failed** (`smoke.log`) |
| Images under test | `running-images.txt` |
| Chaos before/after (19 runs) | see performance-report §11.5 and §11.7 |
| False-404 recount | ✅ **340 runs, 75,649,077 requests, 0** (`false-404-recount.txt`) |
| Credential and personal-data scan of the package | ✅ nothing found (`secret-scan.txt`) |
| Package: extract, build, unit tests, `up --wait`, create + redirect | see `package-check.txt` |

Not executed in this round:
- **PowerShell** (`scripts/bench.ps1`). Installing PowerShell as a .NET tool was refused by this environment's
  automatic permission check, and no other way around that was attempted.
- Terraform validation (CLI download refused earlier).

## Follow-up verification (2026-12-07, host B, `results/verification/20261207T112617Z/`)

After the 16-replica scaling series (§7.5 of the performance report) and the 60-minute soak (§10.2):

| Check | Result |
|---|---|
| Unit tests | ✅ **115 passed**, 0 failed (`unit.trx`, `unit-summary.txt`) |
| False-404 recount over every phase-2 load run against the system | ✅ **321 runs, 71,269,091 requests, 0** (`false-404-recount.txt`, method included) |
| 60-minute soak | ✅ PASS (exit code 0); see `results/soak/20261207T102156Z-5000-60m/NOTES.txt` |
| Credential and personal-data scan of the package | ✅ nothing found (`secret-scan.txt`) |
| Package: extract, build, unit tests, `up --wait`, create + redirect | ✅ (`package-check.txt`) |

Integration tests and the smoke test were **not** re-run in this follow-up (no code changed since the phase-2 final
verification below).

## Phase 2 final verification (2026-12-07, `results/verification/20261207T000516Z/`)

Command: `COMPOSE_FILES="-f docker-compose.yml -f deploy/compose/proxy-build.override.yml" EXTRA_CA_FILE=… ./scripts/verify.sh`.
It ran from a clean state (`docker compose down -v`), on the same 4-vCPU VM, after the last code change (the
Redis invalidation-publish deadline, CHANGELOG).

| Step | Result |
|---|---|
| `dotnet restore` + `dotnet build -c Release` (warnings are errors) | ✅ 0 warnings, 0 errors |
| Unit tests | ✅ **115 passed**, 0 failed |
| Edge-log bridge mapping | ✅ all assertions passed |
| Images (`docker compose build`) | ✅ 5 images, 244–246 MB as reported by Docker |
| Stack on fresh volumes, `up --wait` | ✅ all services healthy; init repeatable (second run made no changes) |
| Integration tests (real Redis, DynamoDB Local, PostgreSQL, Redpanda) | ✅ **28 passed**, 0 failed |
| Smoke test through the edge | ✅ **56 passed, 0 failed** |
| Final benchmark | The 3 knee repetitions in `results/stress/*-final-*` (performance report §6) were run on the final build, apart from the publish fix. That fix touches only the create path when Redis is unreachable; it was measured separately in `results/chaos/20261206T235832Z/`. |
| Credential scan of the package | ✅ no keys, tokens or private keys; only documented local-only development credentials (`secret-scan.txt`) |

Not executed: Terraform `fmt`/`validate`/`plan` (CLI download not permitted), any AWS deployment, the Windows
script, multi-machine runs.

---

## Phase 1 record (2026-11-18/19)


All results below were produced on **2026-11-18/19** in the build environment:
- 4 vCPU, 15 GB RAM VM, Ubuntu 24.04;
- Docker 29.10 + Compose v5.7;
- .NET SDK 10.0.115 (runtime 10.0.15).

**Every component ran on that one VM at the same time**: load generator, edge emulator, 2 redirect replicas, API,
worker, Redis, DynamoDB Local (JVM), PostgreSQL, Redpanda and the Aspire dashboard. The numbers show the mechanisms
working and their relative costs. They are **not** production capacity or SLO measurements; those remain design
targets until measured in a representative deployment. Raw output is in `results/`.

## 1. Commands and results

`./scripts/verify.sh` runs everything below from a clean state (`docker compose down -v` first). In this sandbox it
was run with the proxy build override (`COMPOSE_FILES="-f docker-compose.yml -f deploy/compose/proxy-build.override.yml"`).

| Step | Command | Result |
|---|---|---|
| Restore | `dotnet restore` | ✅ all projects restored |
| Build | `dotnet build -c Release` (warnings are errors) | ✅ **0 warnings, 0 errors** |
| Unit tests | `dotnet test tests/UrlShortener.UnitTests` | ✅ **103 passed**, 0 failed (≈0.45 s) |
| Edge-log bridge mapping | `python3 -I deploy/aws/edge-log-bridge/test_handler.py` | ✅ all assertions passed |
| Images | `docker compose build` | ✅ 5 images. Filesystem 162 MB each (118 MB chiseled base + 44 MB app); Docker reports ~245 MB including compressed blobs. Non-root (uid 1654). |
| Stack | `docker compose up -d --wait` on fresh volumes | ✅ all services healthy (redirect ×2, api, worker, edge, redis, postgres, dynamodb, redpanda; init exited 0) |
| Init repeatable | `docker compose run --rm init` (2nd run) | ✅ "lease already present (left unchanged)", "Migrations applied: none (up to date)" |
| Integration tests | `dotnet test tests/UrlShortener.IntegrationTests` | ✅ **27 passed**, 0 failed (≈14 s) |
| Smoke (end to end through the edge) | `./scripts/smoke.sh` | ✅ **56 passed, 0 failed** |
| Load | `./scripts/load.sh edge`, `./scripts/load.sh origin` | see §3 |
| Failover drill | `init move-lease us-west-2` → create → `move-lease local-1` → create | ✅ `503 not_write_region` while away; `201` after return; allocator slot 0 jumped 33,000 → 100,034,000 (epoch 3 gap) |

The last unit/integration/smoke run happened after the final code change (the consumer-lag fix in §4); its output is
in `results/unit-tests.log`, `results/integration-tests.log` and `results/smoke.log`.

## 2. Required targeted tests → where they are

| Requirement | Test(s) |
|---|---|
| Concurrent alias creation, exactly one winner | `Concurrent_creation_of_one_alias_has_exactly_one_winner` (40 parallel HTTP requests against DynamoDB Local: 1 × 201, 39 × 409); unit `Concurrent_requests_for_one_alias_produce_exactly_one_winner` (64 tasks) |
| Generated code colliding with an alias | `Generated_code_already_owned_by_an_alias_advances_to_the_next_id` (real store, deterministic allocator); unit `Generated_code_already_taken_by_an_alias_advances_and_retries`, `Collision_retries_are_bounded` |
| Distinct links for duplicate destinations | `Duplicate_destinations_get_distinct_codes_that_both_redirect`; smoke §2 |
| 302 behavior, browser vs edge policy | `Redirect_is_302_with_independent_browser_and_edge_cache_policies` (incl. forged edge header, `s-maxage` capped by lifetime); smoke §3 |
| Owner-only stats, anonymous-link policy | `Stats_are_owner_only_and_anonymous_links_are_admin_only`; unit `Stats_are_owner_only`; smoke §6 |
| Expiry across cache layers | `Expired_link_stops_redirecting_on_cached_paths`; unit `Expiry_is_enforced_on_the_redis_path`, `…_in_process_path`; smoke §4 (edge) |
| Disabled links across cache layers | `Disabled_link_stops_redirecting_across_L1_and_redis_immediately`; `Replicated_disable_reaches_regional_redis_and_L1_via_the_stream`; `Stale_cache_fill_cannot_resurrect_a_disabled_link_in_redis`; smoke §5 (edge purge 332–355 ms across runs) |
| Redis degradation | `Redis_outage_keeps_redirects_working_from_dynamodb_and_reports_degraded`; `Mapping_store_and_redis_outage_is_503_never_404`; unit `Store_backpressure_sheds_load_with_503`; smoke §9 (container stopped) |
| Analytics event replay | `Replayed_stream_batches_do_not_change_reported_counts` (full and partial replay, real PostgreSQL); unit dedupe/late tests; smoke §7 (consumer group rewound to offset 0, totals unchanged) |
| Error contract (400/401/403/409/429/503) | `Errors_use_one_problem_details_contract`, `Invalid_api_key_is_401…`, `Anonymous_quota_returns_429_with_retry_after`, `Region_without_the_write_lease_refuses_writes_with_503`, `Id_allocator_outage_fails_creation_with_503…`; smoke §8 |
| Lifecycle / code ownership | `Soft_delete_and_archival_keep_code_ownership`, `Abuse_report_then_admin_disable_workflow`; smoke §5 (retired code reuse → 409) |

## 3. Load test results (measured locally)

Tool: `tools/UrlShortener.LoadTest`, a closed-loop .NET load generator.

| Setting | Value |
|---|---|
| Virtual users | 64 |
| Duration per run | 20 s |
| Links created up front | 2,000 |
| Read:write mix | 100:1 (writes = `POST /api/v1/shorten` through the edge) |
| Key popularity | Zipf(1.0) |
| Viral scenario | 90 % of reads on one key |
| Cold caches | edge purged + Redis link keys deleted + 6 s for L1 to expire |
| Warm caches | 2 passes over all links first |

Results are client-observed latencies, in `results/load-edge.json` and `results/load-origin.json`.

**Through the edge emulator** (`http://localhost:8080`):

| Scenario | Reads/s | Read p50 | **p95** | **p99** | Write p95 / p99 | Edge hit ratio | Errors |
|---|---|---|---|---|---|---|---|
| mixed, cold | 11,474 | 2.53 ms | 12.6 ms | 44.4 ms | 258 / 384 ms | 99.1 % | 0 |
| mixed, warm | 14,553 | 2.66 ms | 9.7 ms | 17.8 ms | 204 / 311 ms | 100 % | 0 |
| viral, cold | 14,376 | 2.75 ms | 9.9 ms | 21.6 ms | 151 / 245 ms | 99.3 % | 0 |
| viral, warm | 15,564 | 2.79 ms | 9.1 ms | 16.7 ms | 125 / 172 ms | 100 % | 0 |

**Origin only** (`http://localhost:8081`, one redirect replica, no edge cache):

| Scenario | Reads/s | p50 | **p95** | **p99** | Served by L1 / Redis / DynamoDB | Errors |
|---|---|---|---|---|---|---|
| mixed, cold | 9,886 | 4.09 ms | 17.1 ms | 34.3 ms | 173,354 / 23,242 / 1,984 | 0 |
| mixed, warm | 10,661 | 4.06 ms | 14.8 ms | 27.3 ms | 191,518 / 22,028 / 9 | 0 |
| viral, cold | 11,965 | 3.28 ms | 12.5 ms | 27.7 ms | 230,450 / 7,246 / 2,062 | 0 |
| viral, warm | 12,839 | 3.00 ms | 11.9 ms | 24.2 ms | 247,852 / 8,982 / 181 | 0 |

**Server-side processing time** (`urlshortener.redirect.duration`, both replicas, 921k redirects over the whole
session, histogram bucket upper bounds):

| p50 | p95 | p99 | p99.9 |
|---|---|---|---|
| ≤ 0.25 ms | ≤ 5 ms | ≤ 25 ms | ≤ 100 ms |

Observations:
- **Shared CPU is the limiting factor.** A read-only edge run (300 links, worker stopped) reached 28,394 reads/s at
  p95 4.4 ms (`results/backlog-gen.json`). The results above are bound by CPU contention on one VM, not by the
  services.
- **Write latency** (p95 125–258 ms) is dominated by DynamoDB Local (a JVM emulator) and PostgreSQL competing for the
  same 4 vCPUs during 10–15k rps of reads. Real DynamoDB conditional puts are single-digit milliseconds.
- **Cold starts**: about one DynamoDB read per link (1,984 for 2,000 links). The viral key was fetched once, thanks to
  coalescing. No 5xx in any run.

## 4. Analytics throughput and freshness (measured locally)

| Measurement | Result |
|---|---|
| Freshness at rest (`freshness.lag_seconds`) | 0.8–2 s |
| Freshness during the co-located 15k rps load test | degraded to 84 s (backlog of ~800k events); redirects unaffected |
| **Backlog drain**, one worker + one PostgreSQL, nothing else running | 284,620 events in 27.4 s including worker start and group join ≈ **10.4k events/s**; steady state 12k/s median, 16k/s max; exactly 284,620 new raw rows (no loss, no duplicates) |
| Count-once across edge + origin | 20 edge clicks (hits and misses) + 5 direct origin clicks + 1 trusted-edge origin request = **25** (smoke §6) |
| Full replay (`rpk group seek --to start`) | totals unchanged (smoke §7) |

Defect found and fixed during verification:
- **Symptom**: the worker drained only ~200 events/s.
- **Cause**: blocking broker calls for lag metrics (`Committed` + `QueryWatermarkOffsets`, 1 s timeouts) after every
  batch.
- **Fix**: lag now uses cached watermarks, throttled to every 5 s. That gave the ~50× improvement above.
- The load tables in §3 were recorded with the worker image from before this fix; the redirect hosts, API and edge
  images were identical to the final ones. The tests and smoke run in §1 were repeated after the fix.

## 5. Limits of this verification

- **Global scale and availability are design targets**:
  - 100k rps, 99.9 % availability, p95 < 100 ms globally.
  - Multi-region behavior: replication lag, Route 53/ARC failover, Aurora global failover.
  - CloudFront and WAF behavior, autoscaling.

  None of these can be measured on one VM.
- **Emulators instead of managed services**:
  - DynamoDB Local (no partitions, no throttling, not representative for latency).
  - Redpanda single node instead of MSK (no SASL/TLS exercised).
  - A purpose-built edge emulator instead of CloudFront. It implements the documented contract (TTL from
    `s-maxage`, viewer-response rewrite, per-request log, purge API), not CloudFront's exact semantics.
- **Not exercised at all**:
  - `ArcWriteLease`, `CloudFrontEdgePurgeBackend`, Kafka SASL/TLS settings, and `Region__LeaseProvider=Route53Arc`.
    They compile and are wired by configuration; only their local counterparts ran.
  - The edge-log bridge Lambda was tested only through its pure mapping function.
- **Terraform** (`deploy/aws/terraform`) was written but **not validated or applied**: no provider registry access
  in this environment, and downloading the Terraform CLI was not permitted.
- **Not implemented** (documented only):
  - analytics store sharding;
  - automated SQL ownership-index reconciliation and post-failover alias reconciliation;
  - MSK Replicator setup;
  - outbound URL scanner.
- **Source material**: the "Section 3 Handout Pack" referenced in the task was not present in the workspace. The
  design follows the requirements as stated in the task prompt; any handout-specific numbers not in the prompt
  (default expiry, exact traffic mix) are assumptions documented in [capacity-and-cost.md](capacity-and-cost.md).
