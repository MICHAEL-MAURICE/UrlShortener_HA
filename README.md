# URL Shortener — a distributed, benchmarked reference implementation (.NET 10)

A complete URL shortener you can run on a laptop, load-test, scale and study. It creates short links, redirects
with `302`, and counts clicks with breakdowns. It is designed around the system-design targets of 100,000
redirects/s, 99.9 % availability and global p95 < 100 ms. **Those targets were not demonstrated here.** What was
measured — on one 4-vCPU machine, with every number traceable to raw files — is summarized below and in
**[docs/performance-report.md](docs/performance-report.md)**.

## Contents
1. [What it does](#1-what-it-does)
2. [Architecture](#2-architecture)
3. [Technology choices](#3-technology-choices)
4. [Getting started](#4-getting-started)
5. [Using the API](#5-using-the-api)
6. [Dashboards and monitoring](#6-dashboards-and-monitoring)
7. [Performance testing](#7-performance-testing)
8. [Measured results (summary)](#8-measured-results-summary)
9. [Deployment](#9-deployment)
10. [Troubleshooting](#10-troubleshooting)
11. [Repository layout](#11-repository-layout)

## 1. What it does

| Requirement | How it is met |
|---|---|
| Shorten URLs | `POST /api/v1/shorten` returns `201`. A new 7-character Base62 code is created per request, even for a repeated URL. Optional custom alias (4–32 chars) and expiry. |
| Redirect | `GET /{code}` returns `302 Found` + `Location`. Missing, expired, disabled or deleted links get `404`. If the mapping cannot be resolved safely, the response is `503`, never a false `404`. |
| Analytics | `GET /api/v1/stats/{code}`: total and unique clicks (HyperLogLog), by country, device, referrer and time. Owner or admin only. |
| Abuse and quotas | URL safety checks (private IPs, credentials in URLs, redirect loops, blocklist) and abuse reports. Per-hour distributed quotas: 10 per anonymous IP, 100 per registered user, 10,000 per premium user. |
| Lifecycle | Disable, soft delete and archive are terminal: a retired code is never reissued, and caches cannot resurrect it. |
| Availability | Stateless hosts, layered caches, replicated stores, a fenced primary write region, and runbooks ([docs/failover-runbook.md](docs/failover-runbook.md)). |

## 2. Architecture

Modular monolith with independently deployable hosts ([ADR-0001](docs/adr/0001-modular-monolith-with-independent-hosts.md)):

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/architecture-dark.svg">
    <img src="docs/images/architecture-light.svg" width="100%" alt="URL Shortener system architecture: clients reach a CloudFront edge cache; misses go through a load balancer to stateless redirect hosts (in-process L1 cache, then Redis, then DynamoDB) and API hosts (DynamoDB conditional put, Redis quotas, PostgreSQL ID blocks). Every 302 is published to Kafka, consumed by analytics workers and aggregated in PostgreSQL. Observability: OpenTelemetry, Prometheus, Grafana; deployed with Docker Compose locally and Terraform on AWS.">
  </picture>
</p>

<sub>Locally the edge is the edge emulator, the load balancer is HAProxy, Kafka is Redpanda and DynamoDB is DynamoDB Local.
Click the image for full size.</sub>

**Request flows:**

| Flow | Path |
|---|---|
| Redirect | Edge cache hit → `302` (logged at the edge). Miss → load balancer → redirect host → L1 → Redis → DynamoDB → `302`. Every layer re-checks expiry and status. |
| Create | API: validate → abuse checks → quota (Redis) → write-lease check → ID block (PostgreSQL) → conditional `PutItem` (DynamoDB) → warm Redis → `201` |
| Analytics | capture → bounded buffer → Kafka (key = short code) → worker batch → idempotent insert + aggregation in one transaction → offsets committed → stats API |

Further reading:
- [docs/architecture.md](docs/architecture.md) — sequence diagrams;
- [docs/data-model.md](docs/data-model.md) — data model;
- [docs/caching.md](docs/caching.md) — cache rules and stale windows.

| Host | Project | Scales on |
|---|---|---|
| Redirect | `src/UrlShortener.Redirect.Host` | request rate / CPU |
| API | `src/UrlShortener.Api.Host` | CPU (bounded by the store's write rate) |
| Analytics worker | `src/UrlShortener.Analytics.Worker` | consumer lag (bounded by the reporting store, see results) |
| Edge emulator (local only) | `src/UrlShortener.Edge.Emulator` | — |

## 3. Technology choices

| Technology | Why |
|---|---|
| .NET 10 / ASP.NET Core minimal APIs | high-throughput Kestrel, low per-request overhead, one language across hosts |
| DynamoDB (local: DynamoDB Local) | one access pattern (get by code), conditional insert for uniqueness, global tables, streams for cross-region invalidation ([ADR-0002](docs/adr/0002-storage-dynamodb-mappings-sql-control-plane.md)) |
| Redis / Valkey | regional cache-aside with version-fenced Lua fills, distributed quotas, invalidation pub/sub |
| PostgreSQL (prod: Aurora) | users, plans, ownership, ID allocator, idempotent click aggregation |
| Kafka API (local: Redpanda; prod: MSK) | durable, replayable click stream |
| HAProxy (prod: ALB) | load balancing across a variable number of replicas |
| OpenTelemetry + Prometheus + Grafana | metrics, traces, dashboards |
| Docker Compose (local) / Terraform on AWS | reproducible local stack / production topology ([ADR-0007](docs/adr/0007-deployment-target-aws.md)) |

## 4. Getting started

### Requirements

| | Minimum (laptop profile) | Recommended (full stack + monitoring + benchmarks) |
|---|---|---|
| CPU | 2 vCPU | 4+ vCPU (the report used 4) |
| RAM | 4 GB free | 8 GB+ (full stack ~6 GB) |
| Disk | 5 GB | 20 GB (images, volumes, results) |
| Software | Docker Engine 24+ with Compose v2 | plus .NET 10 SDK, Python 3 (+ `pip install matplotlib` for charts), `curl` |

Check your machine: `./scripts/bench/prereqs.sh`.

### Start

```bash
git clone <this repository> url-shortener && cd url-shortener
```

```bash
docker compose up -d --build --wait
```

This builds 5 images (non-root, distroless) and starts Redis, PostgreSQL, DynamoDB Local, Redpanda, the `init` job
(creates the table and lease, runs SQL migrations, seeds demo users, creates the Kafka topic), 2 redirect replicas,
the API, the worker, HAProxy and the edge emulator. First build: ~5–10 minutes.

- **Database initialization** is automatic and idempotent. Re-run it with `docker compose run --rm init`.
- **Small machine:** `docker compose -f docker-compose.yml -f deploy/compose/laptop.yml up -d --build --wait`.
- **With dashboards:** add `--profile monitoring` (Prometheus, Grafana, exporters).

Verify everything (56 end-to-end checks):

```bash
./scripts/smoke.sh
```

### Configuration
All settings are environment variables in `docker-compose.yml` (ASP.NET Core `Section__Key` form). The most
important ones:

| Variable | Default | Effect |
|---|---|---|
| `REDIRECT_REPLICAS`, `API_REPLICAS`, `WORKER_REPLICAS` | 2, 1, 1 | instance counts (load-balanced automatically) |
| `Quotas__AnonymousPerHour`, `__RegisteredPerHour`, `__PremiumPerHour` | 10 / 100 / 10000 | creation quotas |
| `Links__DefaultExpiry` | 730 days | default link lifetime |
| `TRACE_SAMPLE_RATIO`, `OTEL_ENDPOINT` | 1.0, Aspire dashboard | tracing (set `OTEL_ENDPOINT=` to disable export) |
| `CACHE_LOCAL_ENABLED`, `CACHE_REDIS_ENABLED`, `CACHE_EDGE_MAX_TTL`, `CACHE_HOT_KEY_THRESHOLD` | true, true, 00:01:00, 3 | cache layers |
| `KAFKA_BATCH_SIZE`, `KAFKA_KEY_SPREAD`, `CLICK_PARTITIONS` | 5000, 1, 12 | analytics tuning (see ADR-0009) |
| `PG_SHARED_BUFFERS`, `PG_MAX_WAL_SIZE` | 512MB, 4GB | PostgreSQL write path |

Demo API keys (local only):

| Key | User |
|---|---|
| `dev-key-alice` / `dev-key-bob` | registered |
| `dev-key-premium` | premium |
| `dev-key-admin` | admin |
| `dev-key-loadtest` | premium with a 10M/h quota override |

## 5. Using the API

Create a link (anonymous):

```bash
curl -s -X POST http://localhost:8080/api/v1/shorten -H 'content-type: application/json' -d '{"long_url":"https://example.com/hello"}'
```

```json
{"short_code":"nI4YX43","short_url":"http://localhost:8080/nI4YX43","long_url":"https://example.com/hello","created_at":"2026-12-06T23:46:14.431Z","expires_at":"2028-12-05T23:46:14.431Z","is_custom":false}
```

Test the redirect (never follow it in tests):

```bash
curl -si http://localhost:8080/nI4YX43 | head -5
```

The response is `HTTP/1.1 302 Found`, `Location: https://example.com/hello`, `Cache-Control: private, no-store`.

Alias with expiry, then stats as the owner:

```bash
curl -s -X POST http://localhost:8080/api/v1/shorten -H 'authorization: Bearer dev-key-alice' -H 'content-type: application/json' -d '{"long_url":"https://example.org/sale","custom_alias":"spring-sale","expires_in_seconds":86400}'
```

```bash
curl -s http://localhost:8080/api/v1/stats/spring-sale -H 'authorization: Bearer dev-key-alice'
```

The full reference, with every error code (400/401/403/404/409/429/503), is in [docs/api.md](docs/api.md). OpenAPI:
http://localhost:8080/openapi/v1.json (copy in [docs/openapi.json](docs/openapi.json)).

## 6. Dashboards and monitoring

Start with `docker compose --profile monitoring up -d --wait`.

| UI | Address | What to look at |
|---|---|---|
| Grafana | http://localhost:3000 (anonymous viewer; admin password `admin-local-only`) | **URL Shortener → Performance & Scaling**, 42 panels: redirects/s, error rates, p50/p95/p99, CPU and memory per service, GC, thread pool, cache layer shares, Redis, DynamoDB latency, PostgreSQL, Kafka lag, events/s, per-instance throughput |
| Prometheus | http://localhost:9090 | raw metrics (`urlshortener_*`, `dotnet_*`, `haproxy_*`, `redis_*`, `pg_*`, `container_*`) |
| HAProxy stats | http://localhost:8404/stats | load distribution across replicas |
| Aspire dashboard | http://localhost:18888 | distributed traces and structured logs |

The metric catalogue and alert thresholds are in [docs/observability.md](docs/observability.md).

## 7. Performance testing

The full guide is [docs/benchmarking.md](docs/benchmarking.md). The essentials:

```bash
dotnet build tools/UrlShortener.LoadTest -c Release
```

**Lightweight benchmark on a laptop** (laptop profile; about 5 minutes):

```bash
./scripts/bench/run.sh laptop
```

**A single run with your own parameters** (open loop = fixed arrival rate):

```bash
dotnet tools/UrlShortener.LoadTest/bin/Release/net10.0/UrlShortener.LoadTest.dll run --target http://localhost:8080 \
  --create-links 2000 --rate 2000 --duration 60s --mix mixed --distribution zipf --out results/adhoc/my-run
```

| Option | Values |
|---|---|
| Load | `--rate N` (open loop) or `--mode closed --vus N` (closed loop) |
| Profile | `--duration`, `--ramp-up`, `--ramp-down`, or `--stages "30s:1000,0s:5000,30s:5000"` |
| Workload | `--mix read-only\|write-only\|mixed` or `--write-fraction`; `--distribution zipf\|uniform`, `--hot-key-share 0.9` (viral) |
| Data | `--dataset FILE` (codes) or `--create-links N` |
| Thresholds | `--max-p95-ms`, `--max-p99-ms`, `--max-error-rate` (exit code 2 on violation) |

Every run writes `summary.json`, `timeline.csv` and latency histograms.

**More instances:** `REDIRECT_REPLICAS=4 docker compose up -d --wait`. HAProxy picks the replicas up through DNS.

| Experiment | Command |
|---|---|
| Stress sweep | `./scripts/bench/stress.sh NAME URL DATASET "1000 5000 10000"` |
| Cold vs warm caches | `./scripts/bench/caching.sh` (cold = edge purged, Redis link keys deleted, L1 expired) |
| Scaling (fixed vs expanding resources) | `./scripts/bench/scaling.sh fixed "1 2 4 8"`, `./scripts/bench/scaling.sh expansion "1 2 4 8"` |
| Analytics pipeline | `./scripts/bench/analytics.sh "1 2 4" 300000` |
| Analytics correctness (worker SIGKILL + full replay) | `./scripts/bench/analytics_correctness.sh 200000 5000 2` |
| CPU / lock profile of a redirect replica under load | `./scripts/bench/profile.sh results/profiling/my-run 5000` (needs `dotnet-trace`) |
| Everything after the baseline, in sequence | `./scripts/bench/campaign.sh` (several hours on 4 vCPU) |
| Spike | `./scripts/bench/spike.sh …` |
| Soak | `./scripts/bench/soak.sh 5000 15m` |
| Failure scenarios | `./scripts/bench/chaos.sh redis-down kafka-down …` (isolated local stack only) |
| Distributed load across machines | `GENERATOR_HOSTS="lg1 lg2" ./scripts/bench/distributed.sh RATE DURATION URL DATASET` (instructions in the guide; not executed here) |
| Charts | `python3 scripts/bench/report.py` → `results/charts/` |

**Monitoring resources during a run:** the Grafana dashboard. Every result directory also gets `metrics.json` and
`resources.csv`: CPU per service, per-core host CPU, memory, network, disk, Redis, PostgreSQL, Kafka lag.

**Interpreting results:**
- Trust a result only if `generator_cpu_percent` is well below 100 per pinned core, `dropped` = 0, and achieved ≈
  offered.
- Treat a rate as end-to-end sustainable only if `kafka_lag_growth_per_s` ≈ 0.
- See *When is a result trustworthy?* in the benchmarking guide.

**Reproducing the reported numbers:** use the same scripts with the defaults in `deploy/compose/bench.yml` (system
under test on cores 0–2, generator on core 3). Each report table names the script and the result directory it came
from.

## 8. Measured results (summary)

Single VM, 4 vCPU (system under test on 3 pinned cores, generator on the 4th). Open loop unless noted. The report
gives medians, repetitions, latency distributions and limits: [docs/performance-report.md](docs/performance-report.md).

| Measurement | Result | Kind |
|---|---|---|
| Redirects, edge path, mixed 100:1, analytics keeping up | **5,000 rps** (3/3 reps; 30-min soak: p95 10.5 ms, p99 28 ms, Kafka lag 0 → 2). 60-min soak on the slower second host: PASS, 0 false 404s, no memory growth, but a standing ~20 s analytics backlog | sustainable (host A); at the limit on host B |
| Redirects, edge path, latency/error thresholds only (p95 ≤ 100 ms, p99 ≤ 250 ms, errors ≤ 1 %) | **~10–12.5k rps** (12.5k: 3/3 pass, median p95 59 ms; 10k: 2/3) | measured |
| Redirects at the origin (no edge cache) | **5,000 rps** (3/3, median p95 15 ms); 7,500 passed 1/3 | sustainable |
| Highest throughput measured | ~19.8k rps (closed loop, 64 VUs, 2,000 links) | peak |
| Creates (`POST /api/v1/shorten`) | ~200–300/s; bound by DynamoDB Local | measured (stand-in-bound) |
| Analytics drain (isolated) | 16.3k events/s (1 worker) → 19.3k (4 workers, PostgreSQL-bound); exact counts after crashes and replay | measured |
| Redirect replicas on the same cores (1/2/4/8; 1–16 on a second host) | 6k / 5k / 6k / 6k rps; second, slower host 5k / 4k / 2k / 2k / 1k. No gain on one machine; each replica costs ~0.12–0.13 cores idle | measured (single machine) |
| Spikes 1k → 10k and 5k → 20k rps | 0 false 404s; recovery 0 s and 5 s; 0.5–0.7 % 503s over each run | measured |
| 10 fault experiments (Redis, DynamoDB, Kafka, PostgreSQL, replicas) | 0 false 404s; cache hits keep serving with the mapping store down (95 % availability) | measured |
| Kafka broker outage, click loss (third host, exact) | 30 s / 120 s outage: 21,405 / 194,766 lost → **0 / 0** after ADR-0011; 240 s: 92,394 lost, all counted | measured (before/after, same host) |
| 100k / 1M rps | not achieved; extrapolated AWS sizing in report §13 | extrapolated / theoretical |

**Not achieved and not claimed:** 100,000 or 1,000,000 redirects/s, 99.9 % availability, global latency. These are
design targets. Reaching them needs multi-machine infrastructure that was not available; the report gives the
extrapolation and its assumptions.

## 9. Deployment

| Target | How | Verified? |
|---|---|---|
| Local / single machine | `docker compose up -d --build --wait` | ✅ executed |
| Multi-machine (Docker) | [docs/deployment.md §Multi-machine](docs/deployment.md#multi-machine-docker): datastores on one host, redirect/API hosts on others, HAProxy pointing at them, generators on separate hosts | ❌ documented, not executed (one machine available) |
| AWS single region | `deploy/aws/terraform` with `enable_secondary_region = false` | ❌ not applied, not validated (no Terraform CLI or provider access) |
| AWS multi-region | `deploy/aws/terraform` (two regions, CloudFront, WAF, ARC, DynamoDB global table, Aurora Global, MSK, ECS Fargate autoscaling) | ❌ not applied |

Prerequisites, costs (representative sizes from ~$3.2k (S, single region) to ~$150k (L, 100k rps peak) per month — estimates, see [capacity-and-cost.md §4.1](docs/capacity-and-cost.md)), autoscaling policies,
security (WAF, IAM least privilege, Secrets Manager, non-root distroless images) and the full resource list are in
[docs/deployment.md](docs/deployment.md) and [docs/capacity-and-cost.md](docs/capacity-and-cost.md).

**Clean up so you are not charged:**
- Local: `./scripts/bench/cleanup.sh` (stops the stack and removes volumes).
- AWS: `terraform destroy`. Deletion protection on DynamoDB and Aurora must be disabled first.

## 10. Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `docker compose up` fails with "port is already allocated" | Ports 8080, 8081, 8090, 8404, 3000, 9090, 18888, 5432, 6379, 8000, 19092 must be free. Stop the other service, or change the left side of `ports:` in `docker-compose.yml`. |
| Containers restart or are OOM-killed | Not enough memory: use `deploy/compose/laptop.yml`, drop `--profile monitoring`, or raise Docker Desktop's memory limit (≥ 6 GB for the full stack). |
| `lb` unhealthy, "Cannot raise FD limit" | The container's open-files limit is too low for `maxconn` in `deploy/compose/haproxy/haproxy.cfg`. Lower `maxconn` or raise the limit. |
| API `503 store_unavailable` or timeouts right after start | DynamoDB Local (JVM) is still warming up. Wait ~1 minute, or run a short warm-up load. |
| `401 unauthenticated` | Wrong API key. `init` must have run with `Init__SeedDemoUsers=true` (default in compose). |
| PostgreSQL connection errors | `docker compose ps postgres`; check `docker compose logs postgres`; connection string in `x-dotnet-env`. |
| Redis unavailable | Redirects keep working from DynamoDB (readiness reports `Degraded`). `docker compose start redis`, then flush link keys if links were disabled meanwhile ([runbook B](docs/failover-runbook.md)). |
| Kafka/Redpanda errors, analytics not updating | `docker compose exec redpanda rpk cluster health`; `rpk group describe analytics-aggregator` shows the lag. Stats lag behind while the worker catches up (`freshness.lag_seconds`). |
| Builds fail behind a corporate TLS proxy | `EXTRA_CA_FILE=/path/ca.crt docker compose -f docker-compose.yml -f deploy/compose/proxy-build.override.yml build` |
| Load generator reports high `late_dispatch_max_ms` or ~100 % CPU | The generator, not the system, is saturated: pin it to its own core (`LOADGEN_CPUSET`), use more generators (`distributed.sh`), or lower the rate. |
| Benchmarks through `localhost` slower than through container IPs | Docker's userland proxy costs CPU. Use `EDGE_URL=http://172.30.0.10:8080` / `ORIGIN_URL=http://172.30.0.11:8081` (default in `scripts/bench`). |
| Common bottlenecks (measured) | analytics ingest into one PostgreSQL; DynamoDB Local for uncached reads and writes; shared CPU between components. See the report's bottleneck table. |

## 11. Repository layout

```text
src/            Domain, Application (use cases, ports), Infrastructure (DynamoDB, Redis, PostgreSQL, Kafka, CloudFront,
                ARC), ServiceDefaults, Redirect.Host, Api.Host, Analytics.Worker, Edge.Emulator, Init
tests/          UnitTests (domain, use cases, load-tool math, phase-2 regressions), IntegrationTests (real infrastructure)
tools/          UrlShortener.LoadTest (run/seed/produce/merge), k6/redirect.js
scripts/        smoke.sh, verify.sh, bench/ (all experiments, collectors, report generator), bench.ps1 (Windows)
deploy/         compose/ (bench, laptop, proxy-build overrides, haproxy.cfg), monitoring/ (Prometheus, Grafana dashboards),
                aws/ (Terraform, CloudFront function, edge-log bridge Lambda)
docs/           architecture, data model, API, caching, capacity & cost, observability, failover runbook, security,
                deployment, benchmarking guide, performance report (+ methodology), verification, ADRs 0001–0011
results/        historical/ (phase 1, unmodified), baseline/, stress/, caching/, analytics/, scaling/, spike/, soak/,
                chaos/, calibration/, profiling/, verification/, distributed/, charts/ (+ chart data)
CHANGELOG.md    phase-2 changes, fixes, rejected experiments, known limitations
```
