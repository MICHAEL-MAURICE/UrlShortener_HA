# Performance report — environment and methodology

Companion to [performance-report.md](performance-report.md). It describes exactly how the numbers there were
produced.

## Execution environment (verified)

| Item | Value |
|---|---|
| Machines | **1** virtual machine. No second machine, Kubernetes cluster or cloud account was available or authorized. Other Claude cloud sessions are separate containers without a private network path to this one, and exposing the system publicly to reach them was out of scope. |
| CPU | 4 vCPU, Intel Xeon @ 2.30 GHz (1 thread per core), 504 MiB L3 reported |
| Memory | 15.7 GiB |
| Disk | virtio block device (`/dev/vda`), ext4 |
| Kernel / OS | Linux 6.18 (Ubuntu 24.04 userland), cgroup v1 |
| Container runtime | Docker 29.10.0 (containerd snapshotter), Compose v5.7.1 |
| .NET | SDK 10.0.115, runtime 10.0.15; Server GC in containers |
| Datastores (local equivalents) | Redis 7.4; DynamoDB Local (JVM, OpenJDK 17, SQLite backend); PostgreSQL 17; Redpanda 24.3.6 (Kafka API) |
| Load balancer | HAProxy 3.2 (ALB stand-in) |
| Monitoring | Prometheus 3.4.1, Grafana 12.0.2, node-exporter 1.9.1, redis_exporter 1.73, postgres-exporter 0.17.1, container-exporter (cgroups) |
| Generators | `tools/UrlShortener.LoadTest` (open/closed loop); k6 0.57.0 for cross-checks |

Every result directory contains `environment.txt` (timestamp, source fingerprint, kernel, CPU, memory, Docker and
.NET versions) and `images.txt` (image ids). The repository has no git commits, so a **source fingerprint** (a
SHA-256 over `src/`, `tests/`, `tools/`, Dockerfile and compose files) identifies the code under test.

## Topology for benchmarks

```text
 core 3 ─ load generator (taskset) · Prometheus · Grafana · exporters · Aspire dashboard
 cores 0-2 ─ edge emulator → HAProxy → redirect ×N → (L1) → Redis → DynamoDB Local
             API ×N · analytics worker ×N · Redpanda · PostgreSQL
```

- Containers are pinned with `cpuset` (`deploy/compose/bench.yml`). Defaults: system under test (SUT) on 0–2,
  generator and observers on 3. Scaling experiments use different CPU sets, noted per experiment.
- Benchmarks address containers by IP (edge `172.30.0.10:8080`, HAProxy `172.30.0.11:8081`), bypassing Docker's
  userland proxy. The historical-equivalent runs use `localhost`, as phase 1 did.
- Even with pinning, the SUT shares the memory bus, L3 cache, kernel and network stack with the generator. This is
  **not** equivalent to separate machines.

## Load generator validation
- **Calibration** against HAProxy's own `/healthz` (no app involved), with the generator on one pinned core:

  | Rate | p95 overhead | p99 overhead | Generator CPU |
  |---|---|---|---|
  | 5k rps | 1.8 ms | 4.2 ms | 58 % |
  | 15k rps | 3.2 ms | 31 ms | 75 % |
  | 25k rps | 3.4 ms | 12 ms | 84 % |
  | 30k rps | 6.5 ms | 85 ms | 90 % |

  On two cores it reached 40k rps cleanly. The first calibration (before fixes) exposed a ~4 s warm-up storm, since
  fixed by warm-up exclusion and a pre-sized thread pool (`results/calibration/`).
- **Implication**: with one generator core, results above ~25k rps, or p99 differences below ~10–30 ms at ≥ 15k
  rps, cannot be attributed to the SUT.
- **Cross-check against k6** at identical rates: see the report.

## Methodology (ADR-0008)
- **Open loop** (constant arrival rate) for every capacity number. Latency is measured from the intended send time
  (coordinated-omission corrected). Overflow beyond 20,000 in-flight requests is counted as dropped iterations.
- **Closed loop** (64 VUs, 20 s) only for the historical-equivalent comparison.
- **Warm-up**: 5 s excluded from statistics (timeline row numbers include it). After container recreation, 30 s of
  discarded traffic.
- **Analytics backlog** is drained (`wait_lag_zero`) before each step, so backlog left by one step does not steal
  CPU from the next.
- **Thresholds per step**: read p95 < 100 ms, read p99 < 250 ms, errors < 0.1 %, no 404 for existing codes,
  achieved ≥ 95 % of offered. Scaling experiments use p95 < 50 ms.
- **"Sustainable"** additionally requires that the Kafka consumer backlog does not grow during the step (end-to-end).
  A rate that passes the thresholds but grows the backlog is reported as *redirect-only sustainable*.

## Workloads

| Name | Keys | Mix | Exercises |
|---|---|---|---|
| mixed | Zipf(s = 1.0) over 50,000 seeded links | 100 reads : 1 write (`POST /api/v1/shorten`) | the common case |
| viral | 90 % of reads on one link, rest Zipf | 100:1 | hot key |
| uniform-200k | uniform over 200,000 seeded links | read-only | persistence layers (cold L1/Redis share) |
| write-only | — | 100 % creates | API, ID allocation, DynamoDB conditional puts, SQL index |
| analytics drain | synthetic click backlog (300k events over 20k links, or 200k over 5k/100k) | — | worker + PostgreSQL in isolation |

Visitors are simulated with 4,096 distinct client addresses through the edge emulator's simulation header. Redirects
are never followed (`AllowAutoRedirect=false`), and no traffic leaves the machine.
