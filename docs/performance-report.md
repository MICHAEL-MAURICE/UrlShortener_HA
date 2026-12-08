# Performance, scalability and production-readiness report

Phase 2 of the URL shortener (December 2026). Every number in this document comes from a result directory under
`results/` that is named next to it. Method and environment details are in
[performance-report-methodology.md](performance-report-methodology.md); how to reproduce everything is in
[benchmarking.md](benchmarking.md).

> **Read this first: what kind of evidence this is.** All measurements come from **one virtual machine with 4 vCPUs**.
> The load generator, the observers and every component of the system under test (SUT) share that machine:
> HAProxy, the edge emulator, 1–16 redirect replicas, the API, the worker, Redis, DynamoDB Local, PostgreSQL and
> Redpanda. No second machine, Kubernetes cluster or cloud account was available or authorized, so:
> - "Replicas" are containers on the same 4 cores. Scaling results show how the software behaves when instances
>   are added, **not** how a multi-machine deployment scales.
> - DynamoDB Local (one JVM on SQLite) stands in for DynamoDB. It caps uncached reads at ~2.5k/s and conditional
>   writes at a few hundred/s, far below the real service.
> - Nothing about AWS (CloudFront, ALB, ElastiCache, MSK, Aurora, autoscaling) was executed.
>
> Every figure is labeled as one of: **measured** (executed here), **sustainable** (measured and met the
> thresholds, including no analytics backlog growth), **peak** (highest measured throughput, ignoring
> thresholds), **extrapolated** (arithmetic on measured per-core costs), **theoretical** (design-level reasoning),
> or **simulated** (local stand-ins for managed services).

## 1. Executive summary

| Question | Answer | Evidence |
|---|---|---|
| Max **sustainable** redirect rate, end to end (edge path, mixed 100:1, analytics keeping up) | **5,000 rps** (sustainable: 3/3 repetitions pass, 30-min soak with Kafka lag 0 → 2, p95 10.5 ms; on the slower host B the 60-min soak passed but kept a standing ~20 s analytics backlog, §10.2). 7,500 rps meets latency thresholds but analytics falls behind (+0.7–1.2k events/s lag growth). | §6, `results/stress/*-final-edge-mixed-r*` |
| Max redirect rate meeting latency/error thresholds (edge path, analytics may lag) | **~10–12.5k rps** (12.5k passed 3/3, median p95 59 ms; 10k passed 2/3; 15k failed in §5). Analytics does not keep up above ~5k rps on this VM. | §6 |
| Max sustainable rate at the origin (no edge cache) | **5,000 rps** (3/3 pass, median p95 15.2 ms, lag growth 0.1/s); 7,500 rps passed 1/3. | §6 |
| Write throughput (shorten) | **~200–300 creates/s** (300/s passed in the API-scaling sweep, 200/s in the earlier sweeps); 400/s fails. Bound by DynamoDB Local conditional puts; more API replicas made it worse. | §6.4, §7.4 |
| Analytics throughput (isolated drain, 1 → 4 workers) | **16.3k → 19.3k events/s**, exact counts; PostgreSQL saturates at 4 workers | §8 |
| Redirect scaling efficiency on fixed cores | **No gain on one VM:** 1 replica 6k rps, 2/4/8 replicas 5k/6k/6k on the same 2 cores (efficiency 100 → 13 %); each replica costs ~0.13 cores idle. On a second, slower host, 1/2/4/8/16 replicas gave 5k/4k/2k/2k/1k: 16 replicas spend 1.93 of 2 cores on overhead. Expansion with 0.25-CPU replicas: 0 → 1k → 4k → 4k (host A). Single-machine contention, **not** distributed scaling. | §7.1–7.5 |
| 100k rps / 1M rps | **Not achieved and not achievable on this hardware.** Peak measured: ~19.8k rps (closed loop, 64 VUs, 2,000 links, edge path, `results/baseline/20261206T183319Z-isolated/`; not sustainable end to end). 100k and 1M are **extrapolated** sizings for AWS (§13), not results. | §13 |
| Correctness under load and failures | **0 false 404s** in all 340 phase-2 load runs against the system (≈ 76 M requests, recounted 2026-12-07 after the host-C runs, incl. spikes, soaks up to 60 min, 10 fault types and the runs marked invalid); analytics counts exact after 2 worker SIGKILLs and a full replay (200k events, HLL unchanged); 0 late 302s after disable/expiry in 35k probes. Losses found: ≈ 67k click events in a 30 s Kafka outage (30 s producer timeout), **changed**: 0 lost in 30 s and 120 s outages, counted drops beyond ~200 s (§11.5); 503 bursts on Redis reconnect (not changed, §11.4). | §9–§11 |

The main improvements of phase 2 were measured before and after on the same machine (§5):
- Edge-path latency at 7.5k rps: p99 125 → 58 ms.
- Analytics no longer falls behind at 5k rps: backlog growth 45 → 0 events/s.
- Analytics drain throughput: one worker 6.2k → 16.3k events/s, and adding workers now helps (4 workers 19.3k).
- 15k rps on the edge path no longer collapses: p95 1,471 → 129 ms, 6,760 → 0 dropped requests.
- Five correctness defects found by load and fault testing were fixed:
  - DynamoDB timeouts returned 500 instead of 503;
  - retried conditional puts were treated as collisions;
  - the logger could block request threads;
  - the rate limiter shared the redirect cache's circuit breaker;
  - creates hung for 5 s during a Redis partition (create timeouts 524–1,368 → 0–1 per run, §11.3).
- A Kafka broker outage no longer loses clicks unless it lasts longer than ~200 s (§11.5, measured on host C):
  - lost clicks in a 30 s outage 21,405 → 0, and in a 120 s outage 194,766 → 0 (exact database reconciliation);
  - a 240 s outage loses 92,394 clicks, every one counted as `producer_queue_full`, with redirect memory capped.
- A change to the L1 clear on Redis reconnect was measured, showed no benefit, and was reverted (§11.4).

## 2. Environment (verified)

| Item | Value |
|---|---|
| Machines | **1** VM at a time (no second host, no Kubernetes, no cloud account). The VM was restarted twice on 2026-12-07: onto a slower host (host B: §7.5, the 60-minute soak in §10.2), then onto a third (host C: §11.7). Results are never combined across hosts. |
| CPU / memory | Host A (everything except §7.5 / 60-min soak): 4 vCPU Intel Xeon @ 2.30 GHz, 15.7 GiB. Host B: 4 vCPU Intel Xeon @ 2.10 GHz, ~20–45 % more CPU per request measured (§7.5). Host C: Xeon @ 2.30 GHz with host B's kernel; generator calibration between A and B (`results/calibration/20261207T151944Z-cpuset3/NOTES.txt`). |
| OS / runtime | Linux 6.18, Docker 29.10.0, Compose v5.7.1, .NET 10.0.115 SDK / 10.0.15 runtime |
| SUT | HAProxy 3.2 → redirect ×N (.NET 10) → L1 → Redis 7.4 → DynamoDB Local; API ×N; worker ×N → Redpanda 24.3 → PostgreSQL 17; edge emulator in front |
| CPU layout (default) | SUT on cores 0–2 (`cpuset`), generator + Prometheus/Grafana/exporters on core 3 |
| Code identity | `environment.txt` in each result directory (source fingerprint; the repository has no commits) |

## 3. Historical baseline and what changed in the measurement

The phase-1 report claimed 15,564 rps edge viral warm, 12,839 rps origin, 28,394 rps read-only with the worker
stopped, and p95 9.1 ms (64 VUs, 2,000 links, 20 s, one 4-vCPU VM). Those files are preserved unmodified, with
SHA-256 sums, in `results/historical/2026-11-18-phase1/`. They are **historical**: produced by different code and
a different harness, and not re-measured as such.

**Historical-equivalent rerun** (`results/baseline/20261206T172509Z-historical/`; same closed-loop method, 64 VUs,
20 s, 2,000 links, `localhost`, no CPU pinning; worker **enabled**; 3 repetitions, median [min–max]):

| Scenario | Phase 1 | Now (median of 3) | p95 now |
|---|---|---|---|
| edge mixed cold | — | 15.0k [12.4–16.8k] | 9.0 ms |
| edge mixed warm | — | 17.2k [16.1–17.3k] | 8.0 ms |
| edge viral cold | — | 15.0k [14.9–15.1k] (n = 2, see note) | 9.4 ms |
| edge viral warm | 15.6k | 17.9k [16.6–18.0k] | 7.5 ms |
| origin mixed warm | 12.8k* | 8.9k [8.8–9.0k] | 14.2 ms |
| origin viral warm | — | 9.4k [9.3–10.1k] | 13.6 ms |

\* Phase 1's origin figure went directly to one replica's published port. The current origin path goes through
HAProxy (added in phase 2), and the analytics worker now actually persists events, which competes for the same
4 cores.

Notes:
- `edge-viral-cold-r3` was perturbed by a concurrent build and is excluded (`PERTURBED-RUNS.txt`). r1–r2 are reported.
- During these closed-loop edge runs the Kafka backlog grew from 88k to 2.06M events: the worker persisted only
  5–6k events/s. **None of these closed-loop rates is sustainable end to end.** This was the first finding of
  phase 2 and led to the analytics work in §8.
- Closed-loop throughput with 64 VUs is latency-bound (`throughput ≈ VUs / latency`). It says little about capacity,
  which is why every capacity figure below is open loop (ADR-0008).

![historical vs now](../results/charts/historical-vs-now.png)

## 4. Load-generator validation

- **Coordinated omission.** The open-loop generator measures latency from each request's **intended** send time.
  When the generator or the SUT stalls, the backlog therefore shows up as latency rather than disappearing. Requests
  that cannot be sent because 20,000 are already in flight are counted as `dropped`.
- **Never follows redirects** (`AllowAutoRedirect=false`). Every long URL points to `example.com`-style
  destinations that are never contacted, and no traffic leaves the VM.
- **Connection pooling / keep-alive**: `SocketsHttpHandler`, `MaxConnectionsPerServer=2048`, keep-alive, no proxy.
  HAProxy uses `http-reuse always` to the replicas.
- **Calibration** against HAProxy's own `/healthz` endpoint (no application code), with the generator pinned to one
  core (`results/calibration/`):

  | Rate | p95 overhead | p99 overhead | Generator CPU |
  |---|---|---|---|
  | 5k | 1.8 ms | 4.2 ms | 58 % |
  | 10k | 2.2 ms | 8.6 ms | — |
  | 15k | 3.2 ms | 31 ms | 75 % |
  | 20k | 3.1 ms | 42 ms | — |
  | 25k | 3.4 ms | 12 ms | 84 % |
  | 30k | 6.5 ms | 85 ms | 90 % |

  With 2 cores the generator was clean to 40k rps; 50k failed. Consequence: on this VM, p99 differences below
  ~10–30 ms above 15k rps are within generator noise. `late_dispatch_max_ms` of 100–160 ms appears in many runs.
  That is the **worst** single tick in the run, typically when the core is shared with Prometheus scrapes. Because
  latency is measured from the intended time, this inflates the reported latency rather than hiding it.
- **Cross-check with k6**: §12.
- **Warm-up**: the first 5 s of every run are excluded from statistics. They are reported separately in
  `summary.json`. Before this was added, a ~4 s thread-pool warm-up storm (~1 s latencies) contaminated the first
  calibration runs.

## 5. Before / after optimizations (open loop, SUT pinned to cores 0–2)

`before` = code at the start of phase 2. `after` = all optimizations in §14. Same machine, same datasets, same
scripts, 30 s steps, warm stack. Thresholds per step: read p95 < 100 ms, p99 < 250 ms, errors < 0.1 %, achieved
≥ 95 % of offered, and no 404 for existing codes. (`results/stress/*-before-*`, `*-after-*`)

**Edge path, mixed 100:1, Zipf(1.0) over 50k links:**

| Offered | p95 before → after | p99 before → after | Kafka backlog growth (events/s) before → after | Pass before / after |
|---|---|---|---|---|
| 2.5k | 15.9 → 6.6 ms | 71 → 14 ms | 13 → 0 | ✗ (0.37 % 503 during a DynamoDB Local stall) / ✓ |
| 5k | 14.3 → 10.2 ms | 43 → 30 ms | 45 → **0** | ✓ / ✓ |
| 7.5k | 31 → 22 ms | 125 → 58 ms | 1,816 → 138 | ✓ / ✓ |
| 10k | 78 → 60 ms | 147 → 125 ms | 3,273 → 681 | ✓ / ✓ |
| 12.5k | 132 → 100.3 ms | 191 → 150 ms | 4,874 → 2,140 | ✗ / ✗ (p95 by 0.3 ms) |
| 15k | **1,471 → 129 ms** | 1,581 → 179 ms | 3,595 → 3,084 | ✗ (6,760 dropped) / ✗ (0 dropped) |

Events persisted at 10k rps rose from 4.2k to 7.5k/s.

**Origin (HAProxy, no edge cache), mixed 100:1:**
- 5k passes in both versions, with p95 31 → 15 ms and backlog growth 919 → 0/s.
- 7.5k fails in both, with p95 111 → 132 ms. After the changes the backlog no longer grows there (1,507 → 0/s):
  analytics now keeps up, and the redirect tier is the limit.
- 10k collapses in both.

**Origin, uniform over 200k links** (most lookups reach DynamoDB Local): 1k passes and 2.5k fails in both versions.
That is the ceiling of DynamoDB Local's read throughput (~2.5k uncached reads/s), not of the application.

**Write-only** (`POST /api/v1/shorten` through the edge): 200/s passes in both; 400/s fails (95 % errors before,
63 % after). The remaining errors are 503s, which used to be 500s and retried-put collisions (§14).

![before-after](../results/charts/before-after.png)
![latency vs rps (after)](../results/charts/rps-vs-latency-after.png)
![cpu vs rps (after)](../results/charts/rps-vs-cpu-after.png)
![errors vs rps (after)](../results/charts/rps-vs-error-rate-after.png)

## 6. Current capacity (final build, 3 repetitions)

### 6.1 Method

`scripts/bench/campaign.sh knee` runs `stress.sh` three times for each path, alternating the two paths.

| Setting | Value |
|---|---|
| Load | Open loop, mixed 100:1 (≈ 1 % creates), Zipf(1.0) over 50k links |
| Steps | 30 s per step after a 5 s warm-up; Kafka lag drained to zero before each step |
| Full pipeline | 2 redirect replicas, 1 API, 1 analytics worker |
| CPU layout | System under test on cores 0–2; generator and observers on core 3 |
| Thresholds per step | p95 ≤ 100 ms, p99 ≤ 250 ms, errors ≤ 1 % |
| Sustainable end to end | The thresholds, **plus** analytics keeps up: no sustained Kafka-lag growth |

- Edge steps: 5k / 7.5k / 10k / 12.5k rps. Origin steps: 2.5k / 5k / 7.5k rps.
- Medians are over the 3 repetitions, with [min–max] where the spread matters.
- Evidence: `results/stress/*-final-{edge,origin}-mixed-r{1,2,3}/steps.csv`, and
  `results/charts/data/final-knee.csv` for the chart.

### 6.2 Edge path (edge emulator → HAProxy → redirect)

| Offered | Passed | Achieved | p50 | p95 median [min–max] | p99 | Errors | Write p95 | Edge hit ratio | Kafka lag growth | Events persisted |
|---|---|---|---|---|---|---|---|---|---|---|
| 5,000 | 3/3 | 5,000 | 1.9 ms | 12.8 [12.4–14.7] ms | 42.5 ms | 0 % | 71 ms | 85 % | −954 … +760/s (noisy; see below) | 3.4k/s |
| 7,500 | 3/3 | 7,500 | 2.2 | 25.9 [18.8–29.1] | 116 | 0.012 % | 596 ms | 95 % | **+677 … +1,223/s** | 4.9k/s |
| 10,000 | **2/3** | 10,000 | 5.6 | 86.9 [35.3–114.7] | 179 | 0.062 % | 1.0 s | 93 % | +2,334 … +3,675/s | 4.7k/s |
| 12,500 | 3/3 | 12,500 | 5.0 | 58.9 [53.2–98.6] | 130 | 0.052 % | 1.0 s | 94 % | +1,377 … +5,221/s | 5.1k/s |

0 dropped requests and 0 false 404s in every step.

- **Meeting the latency/error thresholds:**
  - 12,500 rps passed in all three repetitions; 10,000 failed once (r3: p95 115 ms, 0.84 % errors).
  - The pass/fail line is therefore noisy in the 10–12.5k band on this machine, and the outcome is not monotonic in
    rate.
  - 15,000 rps failed in the §5 sweep (p95 129 ms).
  - **Reported figure: ~10–12.5k rps** ("measured, thresholds met in 5 of 6 runs across the two steps").
- **Sustainable end to end: 5,000 rps.**
  - The 30-minute soak at 5,000 rps (§10.2) held Kafka lag at 0 → 2 events, with p95 10.5 ms.
  - Over the 30-minute soak the worker persisted 4,949 events/s, the full click rate. The backlog peaked at 42.8k
    events (≈ 9 s of clicks) and was back to 2 events at the end.
  - Within a single 30 s step the lag signal at 5k is inconclusive: two of three repetitions grew, one shrank,
    consistent with those transient backlogs. The 30-minute soak is the deciding measurement.
  - The 60-minute soak ran later on the slower host B (§10.2). It passed, but held a standing backlog of ~100k
    events (≈ 20 s) for its last 25 minutes. So 5,000 rps is sustainable on host A, and at the limit on host B.
  - **From 7,500 rps up, lag grew in every repetition.** The worker persisted only ~5k events/s while sharing
    cores 0–2 with the rest of the stack, against 16k events/s when it runs alone (§8.1).
  - So **7,500 rps meets the latency thresholds but is not sustainable end to end on this machine.**
- **Write latency degrades first.** Creates (p95 0.6–1.0 s from 7.5k up) wait on DynamoDB Local's serialized
  conditional puts, which compete for the same cores.

### 6.3 Origin path (HAProxy → redirect, no edge cache)

| Offered | Passed | Achieved | p50 | p95 median [min–max] | p99 | Errors | Kafka lag growth | Redirect CPU | HAProxy CPU |
|---|---|---|---|---|---|---|---|---|---|
| 2,500 | 3/3 | 2,500 | 1.3 ms | 5.1 [3.9–5.4] ms | 10.0 ms | 0 % | ≤ 0 | 0.86 cores | 0.18 |
| 5,000 | 3/3 | 5,000 | 3.1 | 15.2 [13.6–17.2] | 39.5 | 0.010 % | **0.1/s** | 0.90 | 0.27 |
| 7,500 | **1/3** | 7,500 (r2: 6,252) | 8.1 | 117 [68–4,428] | 308 | 1.4 % | +436 … +1,068/s | 0.73 | 0.29 |

- **Sustainable at the origin: 5,000 rps** (3/3 passed; analytics keeps up).
- At 7,500 rps:
  - r2 collapsed: a DynamoDB Local stall coincided with the step, giving 37,444 dropped requests, p95 4.4 s and
    15 % errors.
  - r3 failed on p95 (117 ms) and errors (1.4 %).
  - Only r1 passed.

### 6.4 Writes

- **Create capacity is ~200–300 creates/s in this environment** (§7.4), bound by DynamoDB Local.
- In the mixed runs above, creates are 1 % of traffic: 50–125/s.

![final knee](../results/charts/final-knee.png)

## 7. Horizontal scaling (single VM — read the caveat)

> **Caveat.** All replicas run as containers on the same 4-vCPU VM. These experiments measure **instance overhead
> and contention within one machine**, not distributed scaling. Adding a replica here adds no CPU, memory bandwidth,
> NIC or kernel capacity. No multi-machine scaling result exists in this report.

Method (`scripts/bench/scaling.sh`):
- Origin path through HAProxy; read-only Zipf(1.0) over 50k links; every key prewarmed into L1/Redis.
- The analytics worker is **stopped** (isolated experiment; clicks still go to Kafka). The p95 threshold is
  < 50 ms, stricter than elsewhere.
- Rates step 500 → 25k rps; "max sustainable" = the highest passing step before two consecutive failures.
- Infrastructure (HAProxy, Redis, DynamoDB Local, Redpanda, PostgreSQL, edge, API) is pinned to **core 0**, the
  redirect replicas to **cores 1–2**, and the generator plus observers to core 3.

### 7.1 Fixed resources: N replicas share the same 2 cores (`results/scaling/20261206T201129Z-redirect-fixed/`)

| Replicas | Max sustainable | p95 / p99 at max | Redirect CPU at max | CPU per 1k rps | Speedup | Efficiency |
|---|---|---|---|---|---|---|
| 1 | **6,000 rps** | 5.7 / 16.6 ms | 0.74 cores | 0.12 | 1.00 | 100 % |
| 2 | 5,000 | 6.5 / 62.7 ms | 1.11 | 0.22 | 0.83 | 42 % |
| 4 | 6,000 | 11.6 / 44.4 ms | 1.58 | 0.26 | 1.00 | 25 % |
| 8 | 6,000 | 30.8 / 85.7 ms | 1.78 | 0.30 | 1.00 | 13 % |

<!-- efficiency = speedup / (N / 1) -->

- **Throughput does not scale with replicas on fixed cores, as expected, but the redirect tier is not what
  limits it.** At the 8k step that fails with one replica, cores 1–2 were only ~47 % busy and core 0 ~70 %.
- The likely limit is the shared infrastructure on core 0 plus scheduling latency, not redirect CPU: HAProxy (pinned
  to that core), Redpanda and Redis share it with the rest of the infrastructure. Per-core averages at 2 s resolution
  cannot show sub-second saturation, and this was not resolved further. Treat the attribution as probable, not
  proven.
- **What replicas do cost:** redirect CPU at the same ~6k rps rises from 0.74 cores (1 replica) to 1.78 cores
  (8 replicas), **2.4× per request**. Each replica has its own L1 (lower hit share per replica, more Redis lookups),
  its own GC heaps and thread pool, and its own background work (metrics, Kafka producer). §7.3 measures the fixed
  part.

### 7.2 Resource expansion: each replica gets a 0.25-CPU quota (`results/scaling/20261206T203145Z-redirect-expansion/`)

| Replicas | CPU quota total | Max sustainable | p95 / p99 at max | Redirect CPU |
|---|---|---|---|---|
| 1 | 0.25 | **none** (500 rps: p95 56 ms > 50) | — | 0.23 (at quota) |
| 2 | 0.5 | 1,000 rps | 44 / 78 ms | 0.44 |
| 4 | 1.0 | 4,000 rps | 43 / 71 ms | 0.95 |
| 8 | 2.0 | 4,000 rps | 10 / 30 ms | 1.52 |

- From 2 → 4 replicas (0.5 → 1.0 CPU) capacity grew **4×**: super-linear, because each 0.25-CPU replica first pays
  a fixed cost, and adding replicas adds quota for actual work.
- From 4 → 8 (1 → 2 CPU) it did not grow. At 8 × 0.25 the infrastructure core again binds first, as in §7.1, and
  2 CPUs of quota delivered 4k where 2 unrestricted cores delivered 6k.
- **CFS quota throttling** made small quotas latency-hostile: one replica at 0.25 CPU already missed the 50 ms
  p95 at 500 rps. Replicas below ~0.5 vCPU are not viable for this service.
- **Production consequence:** use fewer, larger tasks. The AWS design uses 2-vCPU tasks, and the 2 vCPU / 50 % CPU
  planning target is consistent with these measurements.

### 7.3 Per-replica fixed cost and runtime settings

`scripts/bench/runtime_tuning.sh` (`results/profiling/20261206T220537Z-runtime-tuning/runtime.csv`): one replica on cores 1–2, prewarmed, read-only Zipf,
30 s per rate. One run per cell.

| Variant | ~Idle (10 rps) CPU | 2,000 rps CPU | 5,000 rps CPU | 5,000 rps p95 / p99 | Memory |
|---|---|---|---|---|---|
| default (Server GC + DATAS, spin limit 70) | **0.134 cores** | 0.60 | 0.75 | 5.5 / 23 ms | 113–145 MB |
| thread-pool spin-wait off (`DOTNET_TP_SPIN_LIMIT=0`) | 0.119 | 0.46 (−23 %) | 0.64 (−14 %) | 12.4 / **128 ms** | 107–125 MB |
| workstation GC (`DOTNET_GC_SERVER=0`) | 0.134 | 0.57 | 0.79 | 8.2 / **195 ms** | 172–196 MB |

- **A replica costs ~0.13 cores while doing almost nothing.** This explains §7.2: a 0.25-CPU replica has about half
  its quota left for requests. It also explains why 8 replicas on fixed cores burn 2.4× the CPU of one (§7.1).
  The fixed cost was not attributed further (candidates: metric collection and export, the Kafka producer's poll
  loop, health checks, GC). Profiling an idle replica is the next step.
- **CPU per request falls with load:** ~300 µs at 2k rps and ~150 µs at 5k (0.60 and 0.75 cores), because the fixed
  cost is amortized and batching (Kafka producer, Redis pipelining) improves. Planning with ~150–250 µs per
  request per replica at moderate load is consistent with these numbers.
- **Spin-waiting is a latency/CPU trade.** Turning it off saved 14–23 % CPU but raised the 5k-rps p99 from 23 to
  128 ms. Workstation GC was worse on both CPU and p99 at 5k. **Defaults kept.** A CPU-constrained deployment that
  can tolerate tail latency could use `DOTNET_TP_SPIN_LIMIT=0`. This is a single-run result and needs repetition
  before anyone relies on it.

### 7.4 API and worker scaling

**API (creates)**: write-only `POST /api/v1/shorten` through the edge, open loop, 1 / 2 / 4 API replicas on the
shared cores 0–2 (`results/scaling/20261206T204642Z-api/`). Pass = errors < 0.1 %; write latency is reported but
was not a threshold in this sweep.

| API replicas | Highest passing rate | write p95 / p99 there | At 400 creates/s | API CPU at 300/s | DynamoDB Local CPU at 300/s |
|---|---|---|---|---|---|
| 1 | 300/s | 17.6 / 30 ms | 4.8 % errors, write p95 1.0 s | 0.43 cores | 0.37 |
| 2 | 300/s | 26 / 174 ms | 25 % errors | 0.51 | 0.33 |
| 4 | 300/s | 240 / 490 ms | 81 % errors | 0.70 | 0.37 |

- **More API replicas did not raise write capacity; they made it worse.** The limit is DynamoDB Local's conditional
  `PutItem` (one JVM over SQLite, serialized writes) on shared cores, and extra replicas only add CPU contention
  and concurrent writers.
- The API does not hold the bottleneck here. Real DynamoDB scales writes by partition (1,000 WCU per partition,
  keys uniformly random), so this result says nothing about AWS write capacity.
- Earlier sweeps passed 200/s and failed 400/s (§5). Within run-to-run variance, ~300 creates/s is the ceiling of
  this environment.
- One anomaly: n = 1 at 200/s had write p95 464 ms while 300/s had 18 ms (a transient DynamoDB Local stall). Every
  step is kept as measured.

Analytics worker scaling is in §8.2: 1 → 4 workers gives 16.3k → 19.3k events/s (PostgreSQL-bound).

### 7.5 Sixteen replicas, re-measured on a second host (2026-12-07)

The 16-replica step was added after the session's VM was restarted. **The restart landed on a different host**:
- CPU "Intel Xeon Processor @ **2.10 GHz**", kernel fc-v1300 (host B);
- every result above: "@ **2.30 GHz**", kernel fc-v1252 (host A).

Host B is slower per core:
- **Generator calibration:** the same command needed ~20 % more generator CPU at the same rate, and the clean range
  ended between 10k and 20k rps instead of ~30k (`results/calibration/20261207T094634Z-cpuset3/NOTES.txt`).
- **An 8-replica control step** sustained 2,000 rps against 6,000 on host A. Every component used 35–45 % more CPU at
  the same rate (`results/scaling/20261207T093639Z-redirect-fixed/`, kept as a partial run).

The whole 1–16 series was therefore **re-measured on host B with the same script**, and it is reported as a separate
series. **Numbers are not mixed across hosts.**

| Replicas | Host A fixed (§7.1) | **Host B fixed** | Host B redirect CPU at max | Host A expansion (§7.2) | **Host B expansion** |
|---|---|---|---|---|---|
| 1 | 6,000 rps | **5,000** | 0.95 cores | none | **none** |
| 2 | 5,000 | **4,000** | 1.28 | 1,000 | **none** |
| 4 | 6,000 | **2,000** | 1.36 | 4,000 | **500** |
| 8 | 6,000 | **2,000** | 1.61 | 4,000 | **2,000** |
| 16 | — | **1,000** | 1.84 | — | **1,000** (quota 4 CPUs, capped by the 2-core cpuset) |

Sources: `results/scaling/20261207T094742Z-redirect-fixed/` and `results/scaling/20261207T100620Z-redirect-expansion/`
(with `NOTES.txt`).

- **On host B, adding replicas on fixed cores reduces capacity monotonically:** 5k → 4k → 2k → 2k → 1k. Host A
  showed a flat line instead, because it had more spare cycles to absorb the overhead.
- **Sixteen replicas use the two cores for overhead.**
  - At only 500 rps, 16 replicas used **1.93 of 2 cores** and 1.8 GB of memory: ~0.12 cores per idle replica, which
    matches the 0.134 cores measured for one idle replica in §7.3.
  - Each replica warms its own L1, so the L1 share fell from 34 % (1 replica) to 10 % (16) at 500 rps. That means
    more Redis lookups per request.
- **Expansion with 0.25 CPU per replica** is below the per-replica fixed cost on this host. One or two replicas
  never passed the 500 rps step. Doubling quota from 1 to 2 CPUs (4 → 8 replicas) raised capacity 4×, from 500 to
  2,000. At 16 replicas the 2-core cpuset, not the quota, is the limit, and the extra overhead lowers capacity to
  1,000.
- **Consequence (same as §7.2, now with a second data point):** on a fixed machine, run one or two large redirect
  processes per host, not many small ones. Real horizontal scaling means adding machines, and that is not measured
  anywhere in this report.

![scaling fixed](../results/charts/scaling-fixed.png)
![scaling expansion](../results/charts/scaling-expansion.png)

## 8. Analytics pipeline

Isolated drains: the workers are stopped, N synthetic click events are produced to Kafka, then W workers are
started and timed until every event is in PostgreSQL. Completion is the **exact DB row count**, not consumer lag
(lag read 0 during a rebalance in one run, which is now marked invalid). Throughput = rows / (last − first
`ingested_at`). Worker and PostgreSQL share the 4 vCPUs with Redpanda. (`results/analytics/`)

### 8.1 One worker: what each change bought (200k events)

| Configuration | 5k links (events/s) | 100k links (events/s) |
|---|---|---|
| start of phase 2 | 6,224 | 5,717 |
| + sparse HyperLogLog | 9,249 | 8,315 |
| + batch 5,000 / 1 s (was 1,000 / 250 ms) | 13,187 | 7,588 |
| + PostgreSQL write tuning | **13,600** | **8,620** |
| + `fillfactor=70` (**rejected**) | 12,358 | 9,350 |
| batch 2,000 / 500 ms + tuning (rejected) | 9,876 | 7,865 |

- Stage timing (new `urlshortener.analytics.stage.duration` histogram), mean per 1,000-event batch, before the
  changes: raw insert 16 ms, hourly upsert 15 ms, dimension upserts 43 ms, HLL uniques 25 ms. The dense 4 KiB
  sketch rewritten per link per batch drove the uniques stage, hence the sparse encoding.
- `fillfactor` was rejected: HOT updates were already ~95 %, and the result was mixed (−9 % / +8 %), within noise.

### 8.2 Worker scaling and the partition key (300k events, 20k links)

| Partition key | 1 worker | 2 workers | 4 workers | 8 workers |
|---|---|---|---|---|
| `event_id` (start of phase 2) | 9,913 | 10,428 | 9,668 | invalid* |
| **short code** (`KeySpread=1`, new default) | **16,340** | **17,813** | **19,310** | 15,487 |
| short code spread over 4 sub-keys (`KeySpread=4`) | 12,037 | 13,984 | 13,397 | 11,523 |

\* The 8-worker `event_id` run ended early: rpk reported lag 0 during a rebalance. It is marked `INVALID.txt`, and
the script now waits for the exact DB count.

- **Speedup with short-code keys: 1.09× at 2 workers, 1.18× at 4, 0.95× at 8** (efficiency 55 %, 30 %, 12 %).
  PostgreSQL (one writer, same cores) saturates at ~19k events/s.
- With `event_id` keys, every worker updated every link's aggregate rows, so adding workers only added row-lock
  waits.
- All runs that completed: **0 lost, 0 duplicated** (raw rows = hourly sum = N).
- Trade-off: with short-code keys, one viral link maps to one partition. `KeySpread` bounds that, at 26–31 %
  throughput cost (capacity-and-cost §2.6).

![worker scaling](../results/charts/analytics-worker-scaling.png)

### 8.3 Correctness under worker crashes and replays

`scripts/bench/analytics_correctness.sh 200000 5000 2` → `results/analytics/*-correctness/`:
1. 200,000 events are produced, and 2 workers drain them.
2. **All workers are SIGKILLed twice**: at 113,394 and at 188,394 persisted events. Uncommitted offsets are
   redelivered.
3. All 200,000 events are **re-published** with identical ids.

| Check | After kills | After full replay |
|---|---|---|
| raw rows | 200,000 | 200,000 |
| hourly sum / country sum / device sum / referrer sum | 200,000 each | 200,000 each |
| links whose hourly total ≠ raw count | 0 | 0 |
| md5 over all HyperLogLog sketches | `60d50832…` | `60d50832…` (identical) |

**Verdict: PASS.** Duplicates are suppressed by the `raw_clicks` primary key inside the same transaction as the
aggregate upserts, and HLL merge is idempotent. The smoke test's replay section (§7 of `scripts/smoke.sh`) verifies
the same property on real redirect traffic.

### 8.4 End-to-end: does analytics keep up with redirects?

In the mixed workloads, every redirect produces one click event:
- Before phase 2, backlog grew at 45 events/s at 5k rps and 1,816/s at 7.5k rps (edge path).
- After, it is 0 and 138/s respectively, and events persisted at 10k rps rose from 4.2k to 7.5k/s (§5).
- In a full-pipeline run the worker shares the cores with the redirect tier, so analytics capacity there is lower
  than in the isolated drains.

Freshness: §10 (soak).

## 9. Caching

Origin path through HAProxy at 3,000 rps open loop, 30 s, 2 replicas; one layer switched per run
(`Cache:LocalEnabled`, `Cache:RedisEnabled`, edge TTL). `results/caching/20261206T190700Z/caching.csv`. "Store" is
DynamoDB Local.

**Zipf(1.0) over 50k links (realistic skew):**

| Layers on | p50 | p95 | p99 | errors | served by L1 / Redis / store | DynamoDB CPU |
|---|---|---|---|---|---|---|
| L1 + Redis (default) | 1.7 ms | 10.4 ms | 38 ms | 0 | 43 % / 53 % / 4.5 % | 0.11 cores |
| Redis only | 1.5 ms | 7.4 ms | 18 ms | 0 | 0 / 100 % / 0 | 0.02 |
| L1 only | 5.7 ms | 118 ms | 196 ms | 0.03 % | 43 % / 0 / 57 % | 0.57 |
| none (store only) | 37 ms | 141 ms | 190 ms | 0.23 % | 0 / 0 / 100 % | 0.71 |

**Uniform over 200k links (worst case for caches):** with L1 + Redis, p95 is 40 ms and there are no errors. Redis
only: p95 247 ms, 2.3 % errors. L1 only and store only: 20–25 % errors. DynamoDB Local tops out at ~2.5k reads/s.

Findings:
- **Redis is the layer that protects the store.** Without it, 57–100 % of lookups reach DynamoDB. With real
  DynamoDB that is a cost and throttling risk, not an outage.
- **Redis-only beat L1 + Redis in this run** (p95 7.4 vs 10.4 ms).
  - The L1 admission threshold (default: a key must be requested 3 times within 1 s) means that for a 50k-key Zipf most keys never qualify,
    yet every request still pays the hot-key accounting.
  - In this run L1 + Redis also had 4.5 % store reads: entries that had expired from Redis since the previous run.
  - L1's value is in the hot-key and stampede cases below, not in long-tail traffic. This is a single run per
    configuration at one rate, so the 3 ms difference is not established beyond noise.
- **Edge on vs off** (edge path, Zipf 50k): edge hit ratio 84.8 %; p95 4.1 vs 16.6 ms; redirect CPU 0.41 vs 0.86
  cores. The edge is the largest single lever.
- **Stampede / hot key** (all traffic on one key, cold): **38 store reads** in total with L1 on or off. Single-flight
  coalescing works per process, so the 38 are the cold fills across 2 replicas plus expiry refills. L1 moves the
  hits from Redis into memory: redirect CPU 0.72 vs 0.94 cores, and Redis CPU 0.018 vs 0.069.
- **Negative caching** (codes that do not exist):
  - Zipf over 50k unknown codes: p95 8 ms, 17,760 store reads.
  - Uniform: 44,130 store reads, p95 196 ms, 2.5 % errors (503 when the store saturates). A miss costs an eventually
    consistent read **plus** a consistent re-read, which guards against a false 404 just after creation, so a
    uniform scan of unknown codes is the most expensive workload.
  - Negative entries are short-lived by design (a 404 must not outlive the link's creation). The edge and WAF rate
    limits are the intended protection against scans.
- **L1 admission threshold**: rerun with prewarm at 6,000 rps, Zipf 50k (`results/caching/20261206T200214Z/`;
  one run each). The first attempt was invalid: Redis was cold, see `INVALID-RUNS.txt` in the earlier directory.

  | Threshold (requests within 1 s) | L1 share | store reads | p95 | p99 | redirect CPU |
  |---|---|---|---|---|---|
  | 1 | 67.6 % | 3 | 9.3 ms | 54 ms | 1.07 |
  | 2 | 54.7 % | 243 (+506 failed during a DynamoDB Local stall, **perturbed**) | 251 ms | 587 ms | 1.03 |
  | 3 (default) | 49.1 % | 1,699 | 16.2 ms | 84 ms | 1.02 |

  A lower threshold admits more of the Zipf tail into L1, and in this run it was faster. The default stays at 3 for
  scan resistance: with threshold 1 any single request caches a key, so a scan over random existing codes fills
  L1 with one-off entries. That trade-off was not measured here (single runs; L1 is size-bounded with LRU-like
  eviction, so the risk is churn, not memory). Operators with skewed traffic can lower it via
  `Cache__HotKeyThreshold`.
- **Invalidation and expiry under load** (`scripts/bench/probe_lifecycle.py` alongside a 3,000 rps edge load;
  `results/caching/20261206T221711Z-lifecycle/`): 20 links disabled and 20 expiring links, each probed at
  50 requests/s through the edge and the origin, 35,086 probe requests in total.

  | Event → first 404 | Origin p50 / max | Edge p50 / max | Links that never returned 404 | 302s after the 60 s bound |
  |---|---|---|---|---|
  | disable (API call) | 38 / 76 ms | 240 / 531 ms | 0 of 20 | 0 |
  | expiry (link's own `expires_at`) | 60 / 153 ms | 70 / 171 ms | 0 of 20 | 0 |

  - The edge never serves a cached 302 for longer than the link's remaining lifetime, because `s-maxage` is capped
    by it. Disables propagate by purge in well under a second here, against a design bound of 60 s.
  - An earlier run of the probe reported negative expiry delays. That was a probe artifact: one reference time for
    all links. It is documented in `results/caching/20261206T200648Z-lifecycle/NOTES.txt`; the probe now uses each
    link's `expires_at`.

![cache layers](../results/charts/cache-hit-ratios.png)

## 10. Spike and soak

### 10.1 Spikes (`results/spike/20261206T210237Z-edge/`)

Edge path, mixed 100:1, Zipf 50k, open loop: 30 s at the base rate → instant jump → 30 s at the peak → back to base
for 60 s. The per-second timelines are in `timeline.csv` and the charts `results/charts/spike-*.png`.

| Spike | Pre-spike p95 | During spike: throughput, worst per-second p95 / p99 | Errors (whole run) | Dropped | Recovery after the spike ends |
|---|---|---|---|---|---|
| 1k → 10k rps (10×) | 2.7 ms | 10,000/s; 328 / 488 ms | 2,040 × 503 (0.52 %): 1,296 failed creates + ~744 reads | 0 | **0 s**; no errors after |
| 5k → 20k rps (4×, above capacity) | 6.2 ms | 19,883/s; 1,096 / 1,360 ms; in-flight hit the 20,000 cap | 7,499 × 503 + 7 timeouts (0.72 %) | 3,496 | **5 s**; 370 errors after |

- **No 404 for an existing code** in either spike (`not_found_on_valid_codes = 0`). Overload shows up as latency
  and 503s, never as wrong answers.
- **Creates fail first.** DynamoDB Local conditional puts time out under contention: write p95 1.2 s and 2.3 s.
  The remaining 503s are reads that missed L1/Redis while the store was saturated.
- **The 20k spike is beyond capacity** (the edge-path knee is ~10k rps, §6). The system queued, not crashed: the
  edge's in-flight requests reached the generator's 20k cap, and it recovered within 5 s of the load dropping.
  A real deployment absorbs this with the edge cache and autoscaling. Neither scales here.

![spike 1k to 10k](../results/charts/spike-edge-1000-to-10000.png)
![spike 5k to 20k](../results/charts/spike-edge-5000-to-20000.png)

### 10.2 Soak (`results/soak/`)

`./scripts/bench/soak.sh 5000 {5m,15m,30m,60m}`
- **Load:** edge path, mixed 100:1 (≈ 50 creates/s), Zipf over 50k links, open loop at 5,000 rps.
- **Pipeline:** the full pipeline was running, analytics worker included.
- **Trace sampling:** 1 %.

The rate is about half of the edge-path knee (§6), which is a plausible "busy but healthy" production operating
point. Per-minute data is in each `analysis.txt` and `timeline.csv`. The trends are from Prometheus.

| Duration | Requests | Read p50 / p95 / p99 / p99.9 | Write p95 / p99 | Errors | 404 on valid codes | Dropped | Kafka lag first → last |
|---|---|---|---|---|---|---|---|
| 5 min | 1.50 M | 1.3 / 8.8 / 23.1 / 83 ms | 72 / 355 ms | 3 × 503 (0.000 %) | 0 | 0 | 34,301 → 1 (backlog from the previous step drained) |
| 15 min | 4.50 M | 1.2 / 7.7 / 19.5 / 60 ms | 86 / 497 ms | 489 × 503 (0.011 %) | 0 | 0 | 0 → 4 |
| 30 min | 9.00 M | 1.4 / 10.5 / 28.3 / 76 ms | 195 / 745 ms | 1,264 × 503 + 7 timeouts (0.014 %) | 0 | 0 | 0 → 2 |

**Stability over 30 minutes:**

| Signal | Start → end of the 30-min run | Verdict |
|---|---|---|
| Per-minute p95 (median of seconds) | 6.6 → 5.5 ms; range 5.7–12.2 ms | No drift |
| Redirect memory (2 replicas) | 286 → 273 MB | Flat (no leak visible in 30 min) |
| Worker memory | 383 → 404 MB | +5 %, within GC variation; needs a longer run to rule out a slow leak |
| Redis memory | 17.5 → 17.6 MB | Flat (bounded by TTLs) |
| Thread pool (redirect) | 8 → 9 threads, queue 0 | No starvation |
| Kafka consumer lag | 0 → 2 events; transient peak 42.8k (≈ 9 s of clicks); 4,949 events/s persisted | Analytics keeps up at 5k rps |
| PostgreSQL database size | 12.9 → 14.7 GB (+1.78 GB, +8.96 M raw click rows) | **≈ 200 bytes per click, ≈ 3.6 GB per hour at 5k rps.** Retention or partition dropping is mandatory in production (raw clicks are kept 30 days by design). |
| DynamoDB Local memory | 1.60 → 1.71 GB | JVM heap growth in the stand-in |

- **Errors came in bursts**, at minutes 9–10, 13 and 21–25. They were `unavailable@store` 503s from DynamoDB Local
  stalls (991 of the 1,264), at the same moments as write-latency spikes (max 5.0 s). They are reads that missed
  L1/Redis while the stand-in store stalled, not a degradation trend. There was no false 404.
- **Raw click rows vs. redirects:** 8,958,874 new rows against 8,910,196 redirects measured by the client. The
  difference (48.7k) is about the size of the 10 s warm-up (≈ 50k requests), which the client excludes from its counts. This is consistent, but
  it is **not** an exact reconciliation; exactness is proven separately in §8.3.
- **The PostgreSQL container's memory figure (4.7–6.6 GB) is mostly page cache** charged to its cgroup. It is not
  backend memory.

![soak 30 min](../results/charts/soak-5000-30m.png)

#### 60 minutes, on host B (`results/soak/20261207T102156Z-5000-60m/`)

Same command and load (`./scripts/bench/soak.sh 5000 60m`). It ran after the VM restart, on **host B** (§2, §7.5),
which needs ~35–45 % more CPU per request. **Do not compare its latencies directly with the three host-A runs
above.** Two further differences in the starting state, kept as measured and described in `NOTES.txt`:

- **Kafka lag was 1.82 M events at the start.** The host-B scaling series (§7.5) stops the analytics worker during
  its runs, and the soak started before that backlog had drained. The worker drained it by minute ~9 at ~7.9k
  inserts/s, competing with the system under test for cores 0–2.
- **The PostgreSQL volume had been recreated by the restart**, so the database was 0.56 GB at the start instead of
  12.9 GB.

| Duration | Requests | Read p50 / p95 / p99 / p99.9 | Write p95 / p99 | Errors | 404 on valid codes | Dropped | Kafka lag first → last |
|---|---|---|---|---|---|---|---|
| 60 min (host B) | 18.0 M | 3.1 / 28.2 / 63.5 / 130 ms | 115 / 556 ms | 1,811 × 503 (0.010 %), 0 timeouts | **0** | 0 | 1,816,360 → 98,131 (inherited backlog drained; see below) |

Verdict: **PASS** on the soak thresholds (p95 ≤ 100 ms, p99 ≤ 250 ms, errors ≤ 0.1 %, 0 false 404s).

| Signal | Over the 60 minutes | Verdict |
|---|---|---|
| Per-minute p95 (median of seconds), median per 10-min block | 22.5 → 19.7 → 19.8 → 20.2 → 20.2 → 16.3 ms; range 12.3–27.6 ms | No drift. The first block is higher while the backlog drained. |
| Redirect memory (2 replicas), minute 0 / 15 / 30 / 55 | 269 / 225 / 232 / 238 MB | Flat after start-up. Two short spikes (to ~310 MB) at minutes 41 and 46, during 503 bursts, returned to baseline. |
| Worker memory | 395 / 477 / 474 / 484 MB | Rose during the backlog drain, then flat for 45 minutes. This answers the open question from the 30-min run: no slow leak visible. |
| API memory | 115 / 124 / 144 / 141 MB | Flat after minute 30 |
| Redis memory | 14 / 21 / 22 / 22 MB | Flat (bounded by TTLs) |
| Thread pools | redirect 8 threads (queue ≤ 2), API 6, worker 6 (queue 0) at the end | No starvation |
| Kafka consumer lag after the drain | ~0–30k until minute ~30; then a **standing backlog of ~70–100k events** (≈ 20 s of clicks): median 100k in minutes 35–40, 98k at the end | **Keeps up, with no margin.** No growth between minute 35 and 60, but unlike host A (0 → 2) it never returned to zero. The worker inserted 4,895–4,936 events/s against ~4,950 clicks/s, with cores 0–2 at 92 % busy. |
| PostgreSQL | 0.56 → 4.61 GB (+4.04 GB, +19.59 M rows) | ≈ 206 bytes per click, matching the 30-min estimate (≈ 3.6–3.7 GB per hour at 5k rps) |
| DynamoDB Local memory | 362 → 634 MB | JVM heap growth in the stand-in, as on host A |

- **Errors came in bursts** at minutes 18, 29, 31–32, 39, 41, 45 and 51. 1,134 of the 1,811 were
  `unavailable@store` (DynamoDB Local stalls), as on host A. There was no false 404.
- **Click rows vs. redirects:** 19,590,000 new rows. The client measured 17,821,329 redirects, and the backlog fell by
  1,718,229, which gives 19,539,558. The difference (50,442) is about the 10 s warm-up (~49.5k redirects), which the
  client excludes. This is consistent, but not an exact reconciliation (§8.3 has the exact one).
- **What this run shows.** On this slower host, with the backlog it inherited, the pipeline ran for 60 minutes
  at 5,000 rps:
  - no latency drift, no memory growth after warm-up, and no false 404s;
  - analytics kept pace, but with a standing ~20 s backlog and cores 0–2 at 92 %.

  **On host B, 5,000 rps is at the edge of end-to-end sustainability, not comfortably inside it.** The sustainable
  figure in §6 (5,000 rps) was measured on host A and stands for host A.

![soak 60 min](../results/charts/soak-5000-60m.png)

## 11. Chaos experiments

### 11.1 Method

Script: `scripts/bench/chaos.sh`.
- **Load:** origin path through HAProxy at 2,000 rps open loop, mixed 100:1 (≈ 20 creates/s), Zipf over 50k links.
- **Timing:** 20 s before the fault, then a 30 s fault, then 40 s after recovery. The exact inject and recover
  times are in `events.log`. `chaos.json` stores the planned offsets.
- **Recorded per experiment:** availability per phase; 404s for valid codes (must be 0); 5xx; client timeouts
  (3 s); worst per-second p99; and the first error-free second after recovery.
- **Correctness check:** a 404 for a code that exists is a *wrong answer*. A 503 or a timeout is an honest
  failure.

Evidence:
- `results/chaos/20261206T222340Z/` holds the first run of all ten experiments. Two of them are marked invalid in
  `INVALID-RUNS.txt`.
- `results/chaos/20261206T224120Z/` holds the reruns of those two.
- `results/chaos/20261206T235832Z/` holds the after-fix measurement of §11.3 (`redis-partition`, `redis-down`,
  rebuilt images).

### 11.2 Results

| Fault (30 s) | Availability before / during / after | 404 on valid codes | What failed | Recovery |
|---|---|---|---|---|
| Analytics worker stopped | 1.0 / 1.0 / 1.0 | 0 | Nothing visible to clients. Clicks queue in Kafka and are drained afterwards. | immediate |
| PostgreSQL stopped | 1.0 / 1.0 / 1.0 | 0 | Nothing on the redirect or create path. Analytics pauses; the worker retries. | immediate |
| DynamoDB +150 ms latency (`tc netem`) | 1.0 / 1.0 / 1.0 | 0 | p99 rose to 158 ms (store misses only; L1/Redis hits are unaffected) | immediate |
| Kafka (Redpanda) stopped | 1.0 / 0.99978 / 0.99986 | 0 | Redirects: 24 × 503 in total, all store misses during a DynamoDB Local stall. **Analytics: ≈ 67k click events lost** with the 30 s producer timeout; 0 after the change in §11.5. | immediate (redirects) |
| One redirect replica killed (SIGKILL) | 0.99962 / 0.99997 / 1.0 | 0 | 17 connection resets in flight. HAProxy removes the replica within its check interval. One p99 spike to 1.0 s after the restart (cold L1, JIT). | immediate |
| Both redirect replicas restarted | 0.989* / 0.948 / 0.99975 | 0 | 3,532 × 503 over 4 s: HAProxy had no healthy backend. p99 2.8 s. | 4 s (s24–27) |
| API killed | 0.9997 / 0.98953 / 0.99877 | 0 | 738 creates failed (503 / reset), because there is one API replica. Redirects unaffected. | 5 s |
| Redis stopped | 0.9999 / 0.97187 / 0.99446 | 0 | Reads fall back to DynamoDB (45,710 store reads). It saturates at ~2.5k reads/s, which gives 1,505 × 503. Also 630 create **timeouts** (§11.3). | immediate |
| Redis network partition | 0.99992 / 0.99132 / 0.98681 | 0 | **All reads succeeded during the partition.** 521–577 creates timed out (§11.3). 1,055 × 503 in the 2 s after reconnect (§11.4). | 2 s |
| DynamoDB stopped | 0.99962 / 0.95362 / 0.97775 | 0 | Cache hits keep working: 95.4 % of all requests succeed with the mapping store down. Store misses and creates get 503 (4,530). | 11 s (DynamoDB Local restart) |

The Redis rows above are from the build **before** the fix in §11.3.

\* Second 24 of the restart run belongs to the fault. `docker restart` was issued about 1 s before the planned
inject offset that the analysis uses as the phase boundary (`events.log`).

**There were 0 false 404s across all 10 experiments: about 1.8 M requests, including every fault window.**
Degradation follows the intended order:
1. Analytics stops first.
2. Then creates.
3. Then cache-miss reads.
4. Cache-hit redirects last.

### 11.3 Defect found: creates hang while Redis is unreachable

- **Symptom.** During the Redis partition, every redirect succeeded, but 1,368 of 1,803 creates (first run) and 524
  (rerun) hit the generator's 3 s timeout. The mapping was already written to DynamoDB, so the client saw a failure
  for a create that had succeeded.
- **Measurements.**
  - Only creates were affected: status 0 = 1,368 timeouts, 201 = 435.
  - Redirects and the rate limiter, both on Redis, failed fast through their 50 ms / 250 ms Polly pipelines.
- **Root cause.** `RedisInvalidationPublisher.PublishAsync` called `PUBLISH` on the multiplexer **directly**. It was
  the only request-path Redis call outside `RedisResilience`. With packets dropped, it waited for
  StackExchange.Redis's async timeout (5 s), longer than the client's 3 s.
- **Change.** The publish now runs through `RedisResilience.Pipeline` (50 ms timeout and the shared breaker), with
  `WaitAsync(ct)`. Callers already treat a failed publish as best effort: L1 entries expire within 5 s anyway, and
  the stream invalidator retries.
  - Regression test: `InvalidationPublisherTests`, a stub multiplexer whose `PUBLISH` never completes. The publish
    must fail within 1 s.
- **Before → after** (same experiment, same load):

| Experiment | Build | Creates OK / timed out (3 s) | Reads 503 during fault | Availability during | Reads 503 in the 5 s after reconnect |
|---|---|---|---|---|---|
| redis-partition | before (`20261206T222340Z`) | 435 / **1,368** | 0 | 0.99038 | invalid run (harness) |
| redis-partition | before, rerun (`20261206T224120Z`) | 1,279 / **524** | 0 | 0.99132 | 1,055 |
| redis-partition | **after** (`20261206T235832Z`) | **1,803 / 0** | 483 (one DynamoDB Local stall, s42–43) | 0.99195 | 1,250 |
| redis-down | before (`20261206T222340Z`) | 1,173 / **630** | 1,062 | 0.97187 | 443 |
| redis-down | **after** (`20261206T235832Z`) | **1,762 / 1** (40 × 503 at reconnect) | **0** | **1.0** | **3,888** |

- **Fixed:** create timeouts during a Redis fault fell from 524–1,368 per run to **0–1**. Every create during the
  partition returned 201 within the normal write latency.
- **Not fixed: the reconnect burst** (§11.4). It appeared in every valid run. Its size varied from 443 to 3,888 ×
  503 over 2–4 s, depending on how many L1 misses hit DynamoDB Local while the Redis breaker was still open. The
  largest burst came in the after-fix `redis-down` run. One run per build cannot show whether the fix changed it:
  the publish shares the breaker with cache reads, but contributes only ~20 calls/s to it. This is reported as
  observed.
- `redis-down` "during" improved from 0.97187 to 1.0. Part of that is the fix (no hanging creates holding
  connections and threads), and part may be run-to-run variance in DynamoDB Local (single runs).

- **Trade-off.**
  - If Redis is slow but alive (> 50 ms per `PUBLISH`), an invalidation is now dropped instead of being delivered
    late.
  - Staleness stays bounded by the L1 TTL (5 s), as documented in [caching.md](caching.md).

### 11.4 Observed, not changed: L1 flush on Redis reconnect

- **What happens.** When the Redis connection is restored, each redirect replica clears its L1. Invalidation
  messages may have been lost while it was disconnected.
- **What was observed.** In the partition rerun, the 2 s after reconnect produced 1,055 × 503 (`unavailable@store`).
  Across all valid Redis runs the burst ranged from 443 to 3,888 × 503 (§11.3 table). The mechanism:
  - all L1 entries were dropped at the same moment;
  - the Redis breaker could still be open for up to 5 s;
  - so L1 misses went to DynamoDB Local, which saturates at ~2.5k reads/s.
- **Why it was not changed.** The clear shortens staleness after a partition: it removes entries filled shortly
  before the reconnect, instead of letting them live up to 5 s. Removing it would not break the documented bound
  (L1 TTL), but it does weaken consistency slightly, so it was left as is.
- **Options.**
  - Defer the clear until the breaker has closed.
  - Expire L1 gradually with jitter instead of all at once.
- **On AWS** the burst would be ~2k reads/s for ~2 s per region against on-demand DynamoDB. That is well within
  capacity, so this is mainly an artifact of the local stand-in.
- **Tried and reverted: defer the clear until the breaker has closed** (host C, §11.7).
  - The change waited for the Redis cache breaker to close, for at most the L1 TTL. Redirect logs showed it worked
    as written: "L1 cleared after 2.4–4.6 s".
  - It **did not reduce the burst.** Over 3 runs per build, 503s in the 10 s after reconnect were:
    - before: 260 / 132 / 84 (`redis-partition`) and 4 / 0 / 38 (`redis-down`);
    - after: 266 / 0 / 15 and 792 / 10 / 444.
  - In the largest after-run burst, the 503 second came *before* the deferred clear (to within the ~1 s timeline
    alignment). On this host, the reconnect itself is enough to stall DynamoDB Local, with or without the clear.
    503s also appear at the moment of injection, when every L1 miss moves to the store at once.
  - Reverted, because it added code without a measured benefit. The burst stays a documented artifact of the local
    stand-in.

### 11.5 Changed: click events survive Kafka outages of up to ~200 s

**First measurement (host A, before the change).**
- The redirect replicas counted `clicks.dropped{reason=delivery_failed}` at an average of 708/s over the 95 s
  Prometheus window, which is **≈ 67k events**. That figure is rate × window, so it is approximate.
- That is about every click generated while Redpanda was down (30 s at ~2k/s), plus the restart time.
- **Cause.** librdkafka retried for `Kafka:MessageTimeoutMs` (30 s) and then dropped the message. Redirects never
  wait for analytics, so only analytics was lost.

**Change.**
- `MessageTimeoutMs` was raised from 30 s to **300 s**.
- The producer queue now has two explicit bounds: `QueueBufferingMaxMessages` = 200,000 (unchanged value, now
  configurable) and `QueueBufferingMaxKbytes` = 65,536 (new).
- When the queue is full, a new click is dropped and counted as `clicks.dropped{reason=producer_queue_full}`.
  Redirects still never wait.
- Clicks that arrive late are accepted: the worker drops only events older than the 30-day raw-retention window.
- Regression test: `KafkaProducerOptionsTests`. Decision record: [ADR-0011](adr/0011-click-producer-outage-buffer.md).

**Measured on host C** (§11.7). Same load (2,000 rps origin path, mixed 100:1). The figures are exact: lost =
redirects counted by the client + 9,903 warm-up clicks − new `raw_clicks` rows. In every run without a Kafka fault,
inserts − redirects was exactly 9,903.

| Broker outage | Build | Redirects | Clicks lost | Counted as dropped | Redirect memory, 2 replicas |
|---|---|---|---|---|---|
| 30 s | before (30 s timeout) | 178,195 | **21,405** | `delivery_failed` (one replica scraped, see NOTES) | — |
| 30 s | after | 178,187 | **0** | 0 | 235 → 363 MB |
| 120 s | before | 356,360 | **194,766** | `delivery_failed` | 435 → 533 MB |
| 120 s | after | 356,367 | **0** | 0 | 321 → 557 MB peak, 512 MB after the flush |
| 240 s | after | 594,001 | **92,394** | **92,394** `producer_queue_full` (exactly the loss) | 502 → 779 MB plateau, 551 MB after the flush |

- **What it costs.** Measured process memory is ~0.66–0.9 KB per buffered click (librdkafka's queue plus the managed
  delivery handles). At the 200k-message cap that is ~130–175 MB per process, against a 4 GB ECS task. The
  240 s run shows the cap holding: memory plateaued at 770–779 MB for the last ~40 s of the outage.
- **What it covers.** The buffer lasts `QueueBufferingMaxMessages ÷ clicks per second per process`. Here that is
  200k ÷ ~990/s ≈ 200 s. In production, edge hits are captured from CloudFront logs rather than by redirect tasks, so
  per-task click rates are lower and the window longer. Beyond it, losses are counted exactly.
- **Not changed.** A process crash still loses whatever is buffered (at most once, as before). Spilling to disk was
  not implemented.

### 11.6 Invalid runs (kept, marked)

- **First redis-partition, "after" phase, and redirect-restart** (`20261206T222340Z/INVALID-RUNS.txt`): the
  harness reconnected Redis without its DNS alias. Fixed in `chaos.sh` and rerun.
- **Unplanned Docker daemon restart** before that campaign: `results/chaos/20261206T2150Z-unplanned-host-restart/`.
  - It showed PostgreSQL WAL recovery of ~225 s after an unclean stop, a side effect of the `max_wal_size=4GB`
    tuning (CHANGELOG).
  - It was not a planned experiment, and no measurement window overlapped it.

- **Host-C calibration attempt started before the stack was up** (`results/calibration/20261207T151459Z-cpuset3/INVALID.txt`):
  all requests failed with status 0. It was rerun as `20261207T151944Z-cpuset3`.
- **Click counters in the host-C "before" campaign covered one replica**, because the driver scraped fixed IPs after
  the containers had moved. The exact database reconciliation is used instead (`NOTES.txt` in that directory).

![chaos timelines](../results/charts/chaos-timelines.png)
![redis fix](../results/charts/chaos-redis-fix.png)

### 11.7 Follow-up on host C (2026-12-07 afternoon)

The VM restarted again before this round, onto a third host. Its calibration
(`results/calibration/20261207T151944Z-cpuset3/NOTES.txt`) puts it between hosts A and B. Every before/after
comparison below ran on host C on both sides.

| Directory | Build | Runs |
|---|---|---|
| `results/chaos/20261207T152126Z-hostC-before/` | phase-2 final | `redis-partition` ×3, `redis-down` ×3, `kafka-down` 30 s and 120 s |
| `results/chaos/20261207T154329Z-hostC-after/` | Kafka change **and** deferred L1 clear | same set |
| `results/chaos/20261207T160627Z-hostC-final/` | Kafka change only (the final build) | `kafka-down` 30 s, 120 s, 240 s |

- `compare.csv` in each directory comes from `scripts/bench/chaos_compare.py`.
- The Kafka results are in §11.5, and the reverted L1 experiment in §11.4.
- The baseline Redis results on host C are much milder than on host A: 0–260 × 503 after reconnect, against
  443–3,888. Availability in the 20 s before each fault was 0.9917–1.0.
- **0 false 404s** in all 19 runs.

## 12. Cross-checks: k6 and multiple generator processes

### 12.1 Two generator processes, merged (`results/distributed/20261206T224445Z-8000/`)

`GENERATOR_CPUSETS="2 3" ./scripts/bench/distributed.sh 8000 30s $EDGE_URL results/datasets/z-50000.txt`

- **Setup.** Two generator processes on **the same VM**, each sending 4,000 rps of the edge-path mix. One was
  pinned to core 3 (the usual generator core) and one to core 2, **a system-under-test core**.
- **What this is.** It exercises the merge path: the per-generator histograms are summed bucket-wise, and the
  merged percentiles are computed from the summed histogram, not by averaging percentiles. It is **not** a
  multi-machine run. The SSH mode (`GENERATOR_HOSTS`) was not executed.

| | Generator 0 (core 2) | Generator 1 (core 3) | Merged |
|---|---|---|---|
| Offered / achieved | 3,999.9 / 3,999.9 rps | 4,000 / 4,000 rps | 7,999.9 / 7,999.9 rps; 0 dropped; 239,996 requests |
| Read p50 / p95 / p99 | 5.6 / 79.0 / 130.6 ms | 5.8 / 79.4 / 136.8 ms | 5.7 / 79.2 / 133.4 ms |
| Errors | 0 | 0 | 0 (all thresholds pass) |
| Generator CPU / worst late dispatch | 45 % / 137 ms | 45 % / 96 ms | — |

- The two generators agree with each other within 1 ms at p95, and the merged distribution falls between them, as
  it should.
- The absolute latency is **worse** than single-generator runs at similar rates (§6). Generator 0 took CPU from the
  system under test on core 2: cores 0–2 averaged 83–88 % busy. The run validates the merge mechanics, not
  capacity.

### 12.2 k6 cross-check

Script: `./scripts/bench/k6-crosscheck.sh $EDGE_URL results/datasets/z-50000.txt "2000 5000 8000"`.
- **Generators:** k6 0.57 (constant-arrival-rate executor) and the .NET generator, run one after the other, each
  pinned to core 3, 30 s each.
- **Workload:** read-only, uniform keys, edge path. Lag was drained before each run.
- **Evidence:** `results/calibration/20261206T235311Z-k6-crosscheck/crosscheck.csv` and `k6-<rate>.log`.

There are two earlier attempts:
- `20261206T200927Z`: failed, marked `FAILED.txt`.
- `20261206T221951Z`: valid run, but k6 was overloaded by 200k metric time series. `NOTES.txt` explains it.

| Rate | k6 achieved | k6 dropped iterations | k6 p50 / p95 / p99 | .NET achieved | .NET p50 / p95 / p99 |
|---|---|---|---|---|---|
| 2,000 | 1,997/s | 79 | 1.7 / 14.7 / 37.9 ms | 2,000/s, 0 dropped | 0.8 / 4.2 / 8.5 ms |
| 5,000 | 4,758/s | 7,274 | 7.8 / 117 / 160 ms | 5,000/s, 0 dropped | 1.3 / 7.5 / 25.0 ms |
| 8,000 | 6,029/s | 59,129 | 97.5 / 312 / 420 ms | 8,000/s, 0 dropped | 1.9 / 21.4 / 95.8 ms |

- **k6 could not generate the load on one core above ~2k rps.**
  - It reported `dropped_iterations` itself (7k at 5k rps, 59k at 8k rps).
  - It grew to 1,467 VUs at 8k rps.
  - The latencies it reported rose sharply at the same time. While it is dropping iterations, that is consistent with generator-side queueing (k6 CPU was not measured separately).
- The .NET generator achieved every rate with 0 dropped requests.
- **At 2k rps, where k6 was nearly keeping up,** the two tools agree on the order of magnitude: p50 1.7 vs 0.8 ms.
  k6's p95 is 3.5× higher. k6 measures from the actual send (service time), so its overhead shows in its own
  numbers. The .NET figure is measured from the intended send time, which is the stricter definition.
- **Conclusion:** this cross-check does not contradict the .NET generator. It cannot validate the generator at
  higher rates, because k6 needs more CPU per request than this one core provides. Validating at higher rates needs
  k6 on its own machine, which was not available. The generator's own calibration against a minimal server (§4)
  remains the main evidence for its accuracy.

## 13. The 100k and 1M rps targets — honest validation

| Claim | Status | Basis |
|---|---|---|
| 100,000 redirects/s achieved | **No.** | Highest measured rate on this VM: ~19.8k rps (closed loop, edge path, 2,000 links; not sustainable end to end); open-loop maximum meeting thresholds ~12.5k rps. The 4-vCPU VM is ~10× too small even if the code were free. |
| 1,000,000 redirects/s achieved | **No.** | Same |
| 100k rps is reachable with the AWS design | **Extrapolated, not demonstrated** | Arithmetic below, on measured per-request costs. Assumes horizontal scaling across machines without new shared bottlenecks. That assumption is **not tested**: §7 shows only that replicas on one machine do *not* scale. |
| 1M rps | **Theoretical** | Needs components that are not implemented (sharded reporting store or ClickHouse; higher edge-log ingestion) |

### 13.1 Measured per-request costs (this VM, Xeon 2.3 GHz)

| Component | Measured | Source |
|---|---|---|
| Redirect replica, cache-hot origin request | ~150 µs CPU at 5k rps, ~300 µs at 2k rps; ~0.13 cores fixed per replica | §7.3 |
| HAProxy (ALB stand-in) | ~40 µs per request (0.24 cores at 6k rps) | §7.1 |
| Edge emulator (CloudFront stand-in) | 0.43 cores at 2.5k rps → 0.60 at 15k rps (edge hit ratio 86–95 %): ~0.4 cores fixed, ~14 µs marginal per request | `results/stress/*-after-edge-mixed` |
| Analytics: event → PostgreSQL | 16k events/s per worker against one PostgreSQL; ~19k events/s per PostgreSQL writer at 4 workers | §8.2 |
| DynamoDB | Not measurable: DynamoDB Local is not representative (≈ 2.5k reads/s) | — |

### 13.2 Extrapolation to 100k rps (design peak)

Assumptions: edge hit ratio 50 % (the design value; 84.8 % was measured locally with Zipf over 50k links), so 50k
rps reach the origins. Graviton vCPUs are assumed comparable to these Xeon vCPUs, which is **unverified**.

| Tier | Arithmetic | Result | Design (capacity-and-cost.md) |
|---|---|---|---|
| Redirect tasks | 50k rps × 150–300 µs = 7.5–15 vCPU busy; at a 50 % CPU target → 15–30 vCPU, plus 0.13 × N fixed | **8–15 tasks of 2 vCPU**, across 2 regions | 25 tasks (2,000 rps/task planning figure, ~2× more conservative) |
| Load balancer | 50k × 40 µs ≈ 2 vCPU of HAProxy-equivalent | ALB, managed | ALB |
| Analytics | 100k events/s ÷ 16–19k per PostgreSQL writer | **6–7 reporting shards** at local per-writer throughput; fewer on larger Aurora writers (unmeasured) | 4 shards (assumes 25k/s per Aurora writer: not measured) |
| Redis | 35k ops/s (design) — far below single-shard capacity | 1 shard would do; 3 for memory and HA | 3 shards |

Conclusions:
- The redirect tier's compute is **not** the risk at 100k rps. The design over-provisions it about 2×.
- **The reporting store is the risk.** Sharding by short code is designed (`IClickSink`) but **not implemented**.
  Without it, analytics would lag at ~19k events/s per region writer, while redirects keep working (the intended
  degradation order).

### 13.3 1M rps (theoretical)

10× the above:
- ~500k rps at the origins at a 50 % edge hit ratio, so ~80–150 redirect tasks.
- Redis at ~350k ops/s needs several shards.
- DynamoDB on-demand at 70k reads/s needs pre-warming, or provisioned capacity.
- 1M click events/s is beyond any PostgreSQL design. It needs the ClickHouse path in ADR-0006 (not implemented)
  and Kinesis/MSK sized for ~1M records/s.
- The CloudFront request bill grows linearly (~$1M/month at list).

None of this was executed or simulated here.

### 13.4 What would be needed to *demonstrate* 100k rps
- Separate machines for the generators: 4+ hosts at ~25k rps per core with the calibrated generator, or k6 clusters.
- Real managed datastores (DynamoDB, ElastiCache, MSK, Aurora) in one region, deployed with the Terraform in
  `deploy/aws/terraform` after `plan` review.
- The redirect tier autoscaled to ~10–15 tasks, the reporting store sharded, and the CloudFront distribution excluded
  or used deliberately (load-testing CloudFront needs AWS approval).
- Estimated cost of a 1-hour 100k rps test: the M-size stack for a day plus ~360M requests (~$400 CloudFront and
  WAF) — roughly $1–2k. **Not authorized and not run.**

## 14. Bottlenecks and optimizations

Tools used:
- `dotnet-trace` CPU sampling (attached through each container's diagnostic socket), with a speedscope export and
  Monitor-wait attribution (`scripts/bench/profile.sh`, `profile_analysis.py`);
- Prometheus per-container CPU (cgroups), .NET runtime counters (GC, thread pool, lock contentions/s), PostgreSQL
  and Redis exporters, HAProxy stats;
- the new per-stage analytics histogram.

Raw evidence: `results/profiling/`.

| # | Symptom | Measurements | Root cause | Change | Before → after | Trade-offs |
|---|---|---|---|---|---|---|
| 1 | Kafka backlog grew during every edge benchmark | lag 88k → 2.06M in the historical runs; worker ≈ 5–6k events/s | Analytics ingest: dense 4 KiB HLL rewritten per link per batch; small batches; `event_id` partition keys forced every worker to touch every link's rows | Sparse HLL; batch 5,000 / 1 s; short-code partition key; PostgreSQL WAL/checkpoint tuning (§8) | 1 worker 6.2k → 16.3k events/s; 4 workers 9.7k → 19.3k; backlog growth at 5k rps 45 → 0/s | Viral link → one partition (`KeySpread` mitigates); 1 s batching adds ≤ 1 s freshness delay; bigger transactions |
| 2 | Write load produced HTTP 500 and "collisions" | 400 creates/s: 95 % errors, 103 collisions, 500s in logs | AWS SDK client `TimeoutException` was not classified as an infrastructure failure; the SDK's retry of a successful conditional put failed its own condition | Timeout → 503; `ReturnValuesOnConditionCheckFailure=ALL_OLD` + same-reservation check | 500s → 0; errors at 400/s 95 % → 63 % (all 503, DynamoDB Local bound); collisions → 0 | One extra comparison on a conflict; no extra round trip in the common case |
| 3 | Thread-pool starvation during error storms | thread-pool queue up to 89 with 5–6 threads; request latency in seconds | Console logger queue (2,500, blocking when full) blocked request threads | `QueueFullMode=DropWrite`, 10,000-entry queue | No blocking (log lines may be dropped under extreme storms) | Lost log lines in a storm; metrics still count every event |
| 4 | Cache reads failed when only writes were stressed | 2,430 limiter timeouts in one run; redirect cache breaker opened | Rate limiter shared the redirect cache's 50 ms Polly pipeline and breaker | Separate limiter pipeline (`RateLimiterTimeoutMs=250`) | Limiter timeouts no longer open the redirect breaker | One more breaker to monitor |
| 5 | Lock contention in degraded runs | 38.8 s of Monitor wait in a 15 s trace, 48.5 % in `ConsoleLoggerProcessor.Enqueue` | One warning per failed store lookup | `LogThrottle` (1 line per 5 s per replica, with a suppressed count) | Log lines during a store outage: 8,951 / 1,895 → 34 / 28 per 70 s. No throughput change in a healthy A/B (not claimed as a speed-up) | Fewer individual log lines; the count is preserved |
| 6 | Hot-key accounting on every request | `HotKeyCache.RecordAccess` still accounts for 6–9 % of Monitor wait at 5k rps Zipf in the **current** build (`*-logthrottle-ab/*/locks.txt`): L1 misses must still be counted | Every request, including L1 hits, updated a shared `ConcurrentDictionary` counter | Check L1 before recording access; pre-built metric tags | **Not measured in isolation.** It is part of the edge-path improvement in §5 (p99 at 7.5k rps 125 → 58 ms), together with #1–#4 | A key cached in L1 stops counting toward re-admission; it is re-admitted after expiry like any other key |
| 7 | 15k rps on the edge path collapsed | p95 1,471 ms, 6,760 dropped | Analytics + error storms + starvation (#1–#4) competing for the same cores | (#1–#4) | p95 129 ms, 0 dropped (still fails the 100 ms SLO) | — |
| 8 | Benchmark artifact: `docker-proxy` | ~40 % of a core at 10k rps, invisible to container CPU accounting | Host-port publishing through the userland proxy | Benchmarks address container IPs | Generator overhead removed from SUT measurements | Historical-equivalent runs keep `localhost` for comparability |
| 9 | Generator warm-up storm | ~1 s latencies in the first 4 s of every run | Thread-pool injection rate, URI allocation | Pre-sized thread pool, pre-built URIs, 5 s warm-up excluded | Clean calibration to 25–30k rps per core | — |
| 10 | Creates timed out while Redis was partitioned; reads were fine | 1,368 / 524 create timeouts (3 s) in two runs, 0 failed reads (§11.3) | Invalidation `PUBLISH` was the only request-path Redis call outside the Polly timeout/breaker; it waited 5 s for the multiplexer timeout | Publish through `RedisResilience.Pipeline` (50 ms) | Create timeouts during a Redis fault: 524–1,368 → **0–1** per run; `redis-down` availability during the fault 0.972 → 1.0 (single runs) | An invalidation is dropped, not delayed, when Redis is slow; staleness still bounded by L1 TTL (5 s) |
| 11 | ~0.13 cores per idle replica; CPU per request higher with more replicas | §7.3: 0.134 cores at 10 rps; 0.74 → 1.78 cores at 6k rps for 1 → 8 replicas | Fixed per-process work (not attributed further); thread-pool spin-wait | **None** (A/B of spin-wait off and workstation GC, §7.3) | Spin-wait off: −14–23 % CPU but p99 23 → 128 ms at 5k rps; workstation GC worse on both | Defaults kept; use fewer, larger tasks |
| 12 | 225 s PostgreSQL unavailability after an unclean restart | WAL replay of ~3.2 GB (`results/chaos/*-unplanned-host-restart/`) | `max_wal_size=4GB`, `checkpoint_timeout=15min` (ingest tuning, row 1) | **None**; documented and made configurable (`PG_MAX_WAL_SIZE`, `PG_CHECKPOINT_TIMEOUT`) | — | Ingest throughput (+3–14 %) against crash-recovery time; redirects do not depend on PostgreSQL |
| 13 | All clicks of a Kafka outage longer than 30 s were lost | ≈ 67k (host A); 21,405 / 194,766 lost for 30 s / 120 s outages (host C, exact) | `MessageTimeoutMs` 30 s | 300 s timeout, explicit queue bounds (200k messages, 64 MiB), overflow counted (§11.5, ADR-0011) | 30 s / 120 s outages: **0 lost**; 240 s: 92,394 lost, all counted | ~0.7–0.9 KB memory per buffered click, ≤ ~175 MB per process; clicks arrive up to 5 min late |

**Remaining bottlenecks, in the order they bind on this VM:**
1. **Total CPU of the 4-vCPU VM.** At 10k rps on the edge path, host CPU is ~73 % busy. At the origin knee
   (~5–7.5k rps), the redirect replicas use ~1 core and HAProxy ~0.3. Postgres, Redpanda and the worker take ~1 more.
2. **DynamoDB Local** for anything uncached: ~2.5k reads/s, a few hundred conditional writes/s.
3. **Single PostgreSQL writer** for analytics: ~19k events/s in isolation.

The first and second are properties of the test environment, not of the design. The third is a real design limit
(sharding is not implemented; see capacity-and-cost §2.6).

**Rejected after measurement:**
- `fillfactor=70` (no effect; HOT already 95 %);
- batch 2,000 / 500 ms (worse than 5,000 / 1 s);
- a lock-free click buffer (the bounded channel was not contended);
- lower trace sampling as a CPU optimization (no measurable CPU difference, §15);
- deferring the L1 clear on Redis reconnect until the breaker closes (no reduction of the reconnect burst, §11.4).

## 15. Observability and telemetry overhead

- `docker compose --profile monitoring up` starts:
  - Prometheus (DNS discovery of every replica, the worker, HAProxy, Redis, PostgreSQL, Redpanda, per-container
    cgroups, node);
  - Grafana with the provisioned dashboard *URL Shortener — Performance & Scaling* (42 panels, generated by
    `deploy/monitoring/grafana/generate_dashboards.py`);
  - the Aspire dashboard (traces/logs over OTLP).
- Instructions are in [benchmarking.md §6](benchmarking.md). Every benchmark stores its Prometheus window next to the
  result (`metrics.json`, `resources.csv`).

**Telemetry overhead** (origin mixed, 5k rps, 2 repetitions each; `results/profiling/*-telemetry-overhead/`):

| Setting | Redirect CPU (cores) | p95 | Redirect memory (2 replicas) |
|---|---|---|---|
| traces 100 % sampled, OTLP export | 0.80 / 0.92 | 36 / 23 ms | 492 / 474 MB |
| traces 1 % sampled | 1.02* / 0.92 | 1,679* / 35 ms | 421 / 412 MB |
| OTLP export off | 0.87 / 0.92 | 34 / 14 ms | 245 / 229 MB |

\* r1 of the 1 % runs was a degraded run (6.5 % errors, a DynamoDB Local stall). It is kept and marked, not removed.

- **CPU: no measurable difference** between full tracing, 1 % sampling and no export, within run-to-run variance.
- **Memory: export roughly doubles redirect working set** (~+200 MB for 2 replicas), from export buffers and
  activity objects.
- Decision: benchmarks after this point run with `TRACE_SAMPLE_RATIO=0.01`. That keeps traces available while
  bounding memory, and it is the recommended production setting (tail-based sampling in the collector for errors).

## 16. Infrastructure as code and deployment

- **Terraform** (`deploy/aws/terraform`):
  - `fmt`, `init`, `validate` and `plan` were **not run**: the CLI could not be installed in this environment, and
    no AWS account was authorized. A python-hcl2 parse check was also not permitted.
  - The templates were reviewed manually. Phase-2 changes: a single-region toggle, a `datastore_sizing` variable,
    and the measured analytics settings. Findings and open items: `results/terraform/REVIEW.md`.
  - **Nothing was applied, and no billable resource was created.**
- **Deployment guides**: [deployment.md](deployment.md) covers local/laptop, single machine (executed), multi-machine
  Docker (not executed), AWS single region and AWS two regions (not applied).
- **Sizes and monthly cost estimates**: [capacity-and-cost.md §4.1](capacity-and-cost.md#41-representative-sizes-estimates).
  - S (single region, ~1M redirects/day): ~$3.2k.
  - M (10k rps peak): ~$23k.
  - L (100k rps peak): ~$150k.

  All are list-price estimates, not quotes.

## 17. Limitations of this evidence

1. **One machine.** The generator, observers and SUT share 4 vCPUs (partly mitigated by cpusets). No result here
   demonstrates multi-machine scaling, network costs between tiers, or regional behavior.
   After VM restarts, §7.5 and the 60-minute soak ran on a slower host B, and §11.7 on a third host C. Each is
   reported separately and never combined with host-A numbers.
2. **Local stand-ins.**
   - DynamoDB Local bounds every uncached path: ~2.5k reads/s, ~300 conditional writes/s, occasional stalls of a
     few seconds that show up as 503 bursts (marked in the affected runs).
   - The edge emulator is not CloudFront: no global POPs, no Origin Shield, no request collapsing across POPs.
   - Single-node Redpanda is not MSK with RF 3.
3. **Repetitions.**
   - The final capacity steps (§6) and the historical baseline have 3 repetitions.
   - Most single-factor experiments (cache layers, admission, runtime settings, telemetry) have 1–2. Differences
     smaller than the run-to-run spread are reported as "not established". For example, two identical 5k-rps
     origin steps measured p95 15.0 and 32.7 ms.
4. **Generator limits.** One pinned generator core is clean to ~25k rps for p95, but p99 overhead reaches tens of ms
   above ~15k rps. `late_dispatch_max_ms` of 100–200 ms appears in many runs (the worst tick, while sharing core 3
   with Prometheus). Because latency is measured from the intended time, this inflates the reported latencies.
5. **Soak length.** 5, 15 and 30 minutes (host A) and 60 minutes (host B) were run (§10.2). Nothing longer than 60 minutes was run. Slow leaks hidden in the GC noise of a 60-minute window, and PostgreSQL retention or partition jobs, are therefore untested.
6. **Not executed:** SSH-distributed generation; Windows or PowerShell (`scripts/bench.ps1`; installing PowerShell on Linux was refused by the environment); any AWS component; Terraform
   validation; Kubernetes (no manifests exist).
7. **Unplanned event.** The host's Docker daemon was restarted once (~21:50 UTC) between experiments. It is
   documented in `results/chaos/*-unplanned-host-restart/`, and no measurement window overlapped it.

## 18. Index of evidence

| Directory | Contents |
|---|---|
| `results/historical/2026-11-18-phase1/` | Phase-1 files, unmodified, with SHA-256 sums |
| `results/calibration/` | Generator calibration, k6 cross-checks (one failed attempt marked `FAILED.txt`) |
| `results/baseline/` | Historical-equivalent (closed loop) and isolated baselines; `INVALID-RUNS.txt`, `PERTURBED-RUNS.txt` |
| `results/stress/` | Before/after sweeps, final repetitions |
| `results/scaling/` | Redirect fixed/expansion, API |
| `results/analytics/` | Drains, worker scaling, correctness, rejected experiments |
| `results/caching/` | Layers, edge, stampede, negative, admission, lifecycle probe |
| `results/spike/`, `results/soak/`, `results/chaos/` | Timelines and analyses |
| `results/distributed/` | Two local generator processes, merged |
| `results/profiling/` | CPU/lock traces, log-throttle A/Bs, telemetry overhead, runtime settings |
| `results/terraform/` | Review record |
| `results/verification/` | Build, unit, integration and smoke logs of the final verification |
| `results/charts/` (+ `data/`) | Every chart in this report and the exact CSV it was drawn from |

Each run directory contains:
- `command.txt`, `bench-env.txt`, `environment.txt` (source fingerprint), `images.txt`;
- `summary.json`, `timeline.csv`, latency histograms, `metrics.json`/`resources.csv`;
- `exit-code.txt`.

