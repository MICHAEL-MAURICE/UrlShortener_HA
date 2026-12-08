# Benchmarking guide

How to reproduce every measurement in [performance-report.md](performance-report.md), on a laptop or a larger
machine. Everything is script-driven; results land in `results/<category>/<UTC timestamp>-<name>/`.

## 1. Tools

| Tool | What it is | Why |
|---|---|---|
| `tools/UrlShortener.LoadTest` (`run`) | .NET load generator: **open loop** (target arrival rate, `--rate`) or **closed loop** (`--mode closed --vus`), stages/ramps, warm-up, Zipf/uniform/viral key choice, read/write mix, log-linear latency histograms (≤ 0.1 % error), per-second timeline, pass/fail thresholds, run ids | Main generator. Open-loop latency is measured from the **intended** send time, so it is free of coordinated omission. |
| `… seed` | Bulk-loads N active mappings straight into DynamoDB (production item format) | Large cold datasets (200k+) without going through the API's quotas |
| `… produce` | Publishes N synthetic click events to Kafka | Isolated analytics-worker benchmarks with exact expected counts |
| `… merge` | Merges result directories from several generators (bucket-wise histogram sum) | Distributed load generation |
| `tools/k6/redirect.js` | k6 constant-arrival-rate script | Cross-check with an established tool |
| `scripts/bench/collect.py` | Pulls per-service CPU/memory, per-core host CPU, network, disk, Redis, PostgreSQL, Kafka lag, GC, thread pool, LB stats from Prometheus for the exact run window | Resource data next to every result |
| `scripts/bench/summarize.py` | One CSV row per run (latency, throughput, errors, CPU by service, cache layers, lag growth) | Tables and charts |
| `scripts/bench/report.py` | Generates every chart in `results/charts/` plus the CSV it was drawn from | Report |

Build the tool once: `dotnet build tools/UrlShortener.LoadTest -c Release`.

## 2. Profiles

| Profile | Command | Machine |
|---|---|---|
| Laptop (≈ 2 vCPU, 4 GB) | `./scripts/bench/run.sh laptop` | Starts the stack with `deploy/compose/laptop.yml` (1 replica per service, small heaps, no trace export), creates 500 links, runs 60 s at 300 rps mixed plus a 200→2,000 rps read step test |
| Quick (4+ vCPU) | `./scripts/bench/run.sh quick` | Stress sweep through the edge up to 10k rps (~5 min) |
| Full | `./scripts/bench/run.sh full` | Every experiment below (several hours on 4 vCPU) |

Check prerequisites first: `./scripts/bench/prereqs.sh`.

## 3. Topology and CPU isolation

```bash
docker compose -f docker-compose.yml -f deploy/compose/bench.yml --profile monitoring up -d --wait
```

`deploy/compose/bench.yml` pins containers to CPU sets from environment variables. Defaults are the 4-vCPU layout
used for the report:

| Variable | Default | Meaning |
|---|---|---|
| `SUT_CPUSET` | `0-2` | infrastructure, edge, lb, api, worker |
| `REDIRECT_CPUSET` / `REDIRECT_CPUS` | `0-2` / `0` | redirect replicas; optional per-replica CPU quota |
| `OBS_CPUSET` | `3` | Prometheus, Grafana, exporters |
| `LOADGEN_CPUSET` | `3` | the load generator (`taskset`) |
| `REDIRECT_REPLICAS`, `API_REPLICAS`, `WORKER_REPLICAS` | 2 / 1 / 1 | instance counts behind HAProxy / in the consumer group |
| `TRACE_SAMPLE_RATIO`, `OTEL_ENDPOINT` | 1.0 / Aspire | telemetry (set `OTEL_ENDPOINT=` to disable export) |
| `CACHE_LOCAL_ENABLED`, `CACHE_REDIS_ENABLED`, `CACHE_EDGE_MAX_TTL` | true / true / 00:01:00 | cache experiment switches |
| `KAFKA_BATCH_SIZE`, `KAFKA_BATCH_WINDOW_MS`, `CLICK_PARTITIONS` | see compose | analytics tuning |

Benchmarks address containers by IP: edge `http://172.30.0.10:8080`, HAProxy `http://172.30.0.11:8081`. Going
through `localhost` adds Docker's userland `docker-proxy`, which was measured at ~40 % of a core at 10k rps. That
cost sits outside every container's CPU accounting and is a harness artifact. Override with `EDGE_URL` and
`ORIGIN_URL`.

## 4. Experiments

| Experiment | Command | Output |
|---|---|---|
| Generator calibration | `RATES="5000 10000 20000 30000" ./scripts/bench/calibrate.sh` | `results/calibration/` |
| Baseline, phase-1 conditions | `./scripts/bench/baseline.sh historical 3` | `results/baseline/*-historical/baseline.csv` |
| Baseline, isolated | `./scripts/bench/baseline.sh isolated 3` | `results/baseline/*-isolated/` |
| Step / stress | `./scripts/bench/stress.sh NAME URL DATASET "2500 5000 …" --mix mixed --distribution zipf` | `steps.csv` |
| Cache layers | `./scripts/bench/caching.sh [layers\|edge\|stampede\|negative\|all]` | `caching.csv` |
| Invalidation/expiry under load | `python3 scripts/bench/probe_lifecycle.py --edge $EDGE_URL --origin $ORIGIN_URL --api $EDGE_URL --out DIR` | `lifecycle-probe.json` |
| Analytics drain (1/2/4/8 workers) | `./scripts/bench/analytics.sh "1 2 4 8" 300000 5000` | `drain.csv`, `workers-N/lag.csv` |
| Analytics correctness (SIGKILL workers mid-drain, then replay every event) | `./scripts/bench/analytics_correctness.sh 200000 5000 2` | `checks.csv`, `verdict.txt` |
| Redirect scaling | `./scripts/bench/scaling.sh fixed "1 2 4 8"` and `./scripts/bench/scaling.sh expansion "1 2 4 8"` | `scaling.csv` |
| k6 cross-check | `./scripts/bench/k6-crosscheck.sh $EDGE_URL results/datasets/z-50000.txt "2000 5000 8000"` | `crosscheck.csv` |
| CPU / lock profile | `./scripts/bench/profile.sh OUT_DIR 5000` (`dotnet tool install -g dotnet-trace`) | `locks.txt`, `redirect.nettrace`, speedscope JSON |
| Whole remaining campaign | `./scripts/bench/campaign.sh [step …]` | one log under `results/` |
| Spike | `./scripts/bench/spike.sh edge $EDGE_URL DATASET "1000:10000 5000:20000"` | `recovery.txt` |
| Soak | `./scripts/bench/soak.sh 5000 15m` | `analysis.txt` |
| Chaos | `./scripts/bench/chaos.sh [redis-down kafka-down …]` | `analysis.txt` per experiment |
| Distributed generators | `GENERATOR_CPUSETS="2 3" ./scripts/bench/distributed.sh 20000 60s $EDGE_URL DATASET` (local) or `GENERATOR_HOSTS="lg1 lg2" …` (SSH) | `merged/merged-summary.json` |
| Charts | `python3 scripts/bench/report.py` | `results/charts/*.png` + `results/charts/data/*.csv` |
| Clean up | `./scripts/bench/cleanup.sh` | stops the stack and deletes volumes; keeps `results/` |

Datasets: `./scripts/bench/...` seeds them on demand (`results/datasets/z-50000.txt`, `u-200000.txt`). Seeding
runs at ~700 items/s against DynamoDB Local.

## 5. Reading a result directory

| File | Contents |
|---|---|
| `summary.json` | Configuration; offered vs achieved rps; status codes; error and timeout rate; read latency from the intended start (p50/p90/p95/p99/p99.9/max); service time from the actual send; write latency; generator CPU and dispatch lateness; server-side layer counters; edge hit ratio; threshold verdict |
| `timeline.csv` | Per second: offered, dropped, reads, writes, ok, 404, errors, timeouts, 429, 5xx, max in-flight, p50/p95/p99/max. The first `--warmup` seconds are warm-up. |
| `histogram-*.csv` | Full latency distributions: `upper_bound_us,count,cumulative_fraction` |
| `metrics.json`, `resources.csv` | Prometheus window: CPU by service, per-core host CPU, memory, network, disk, Redis, PostgreSQL, Kafka lag, GC, thread pool |
| `command.txt`, `bench-env.txt`, `environment.txt`, `images.txt` | Exact command, CPU sets and replica counts, host/software versions, source fingerprint, image ids |
| `exit-code.txt` | 0 = thresholds met, 2 = violated |

### When is a result trustworthy?

- **`generator_cpu_percent` must stay well below 100 % per pinned core, and `late_dispatch_max_ms` must stay small.**
  If not, the generator is the bottleneck. Calibration on this VM showed one core sustains ~25–30k rps with p95
  overhead ≤ 3 ms, but its p99 overhead can reach tens of ms above ~15k rps.
- **Achieved ≈ offered, `dropped` = 0, and `max_inflight` is not growing.** Otherwise the system is saturated.
- **`kafka_lag_growth_per_s` ≈ 0.** If it is positive, redirects are keeping up but analytics is falling behind, so
  the rate is not sustainable end to end.

## 6. Monitoring during a run

Start the stack with `--profile monitoring`, then:

| UI | Address | Notes |
|---|---|---|
| Grafana | http://localhost:3000 | Anonymous viewer; admin password `admin-local-only` (local only). Dashboard **URL Shortener → URL Shortener — Performance & Scaling**. |
| Prometheus | http://localhost:9090 | |
| HAProxy stats | http://localhost:8404/stats | Per-replica sessions and request rates |
| Aspire dashboard | http://localhost:18888 | Traces and structured logs (OTLP) |

The Grafana dashboard covers:
- throughput by outcome;
- load distribution per replica;
- latency percentiles;
- CPU and memory per service;
- GC, allocations and the thread pool;
- origin traffic by cache layer and Redis hit ratio;
- DynamoDB latency;
- PostgreSQL commits and inserts;
- Kafka lag and analytics events/s;
- per-instance throughput (scaling).

Per-container CPU comes from `container-exporter` (`scripts/bench/container_exporter.py`). It reads cgroups
directly, because cAdvisor could not discover containers on the benchmark VM's Docker setup.

## 7. Distributed load generation across machines

1. On each generator host, install the .NET 10 runtime, then
   `dotnet publish tools/UrlShortener.LoadTest -c Release -o /opt/urlshortener-loadtest`.
2. Copy the dataset file (for example `results/datasets/z-50000.txt`) into that directory.
3. Make the system under test reachable from the generators: publish the edge on a private network interface, and
   never expose it publicly.
4. Run `GENERATOR_HOSTS="lg1 lg2 lg3" REMOTE_DIR=/opt/urlshortener-loadtest ./scripts/bench/distributed.sh 60000 120s http://<edge-ip>:8080 results/datasets/z-50000.txt`.
   Each generator sends `RATE/K`, and the results are merged exactly.

The SSH mode was **not** exercised in the benchmark environment: only one machine was available. The local mode
(several pinned processes on one machine) was.

## 8. Windows

`scripts/bench.ps1` covers start, smoke, a single load run, and stop. It has not been executed (no Windows host
was available). The experiment scripts are Bash; on Windows run them from WSL2.
