# ADR-0008: Benchmark methodology — open loop, CPU isolation, "sustainable" defined by more than peak RPS

**Status:** accepted (phase 2)

## Context
Phase 1 reported 15.6k rps through the edge from a **closed-loop** generator (64 virtual users) sharing 4 vCPUs with
every service. Re-running it in phase 2 showed two problems:

1. **Closed-loop throughput is latency-bound, not capacity-bound.** 64 users ÷ ~4 ms ≈ 16k rps, while the machine
   still had idle CPU. Closed loops also hide queueing: the same system measured p95 ≈ 8 ms closed-loop but
   p95 = 14 ms at only 5k rps open-loop.
2. **The harness itself distorted results:**
   - `localhost` traffic passed through Docker's userland `docker-proxy` (~40 % of a core at 10k rps, outside every
     container's CPU accounting);
   - the generator's thread-pool and connection warm-up produced ~1 s latencies in the first seconds;
   - a freshly recreated stack (cold JVM in DynamoDB Local) failed writes for about a minute.

## Decision
- **Primary method: open loop** (`--rate`). Latency is measured from each request's *intended* start, so it is
  coordinated-omission corrected. If in-flight requests reach `MaxInflight`, the request is dropped and counted.
  Closed-loop runs exist only to reproduce phase-1 conditions.
- **Isolation:** the system under test is pinned to cores 0–2; the generator and observers to core 3
  (`deploy/compose/bench.yml`, `taskset`). Benchmarks address containers by IP (no docker-proxy). The generator was
  calibrated against a zero-cost endpoint: one core sustains ~25–30k rps with p95 overhead ≤ 3 ms. Every result
  records generator CPU and dispatch lateness.
- **Warm-up** (default 5 s) is excluded from statistics. Recreated stacks run a 30 s discarded warm-up.
- **Step definition: a step passes when all of these hold:**
  - read p95 < 100 ms;
  - read p99 < 250 ms;
  - error rate < 0.1 %;
  - no 404 for existing codes;
  - achieved ≥ 95 % of offered.
- **Maximum sustainable throughput** = the highest passing step that is also sustainable end to end: Kafka consumer
  lag must not grow (`kafka_lag_growth_per_s ≈ 0`). Otherwise the result is reported as *redirect-only
  sustainable*, with the analytics backlog growth rate stated next to it.
- **Repetitions:** key scenarios 3×, reporting median and min–max. Runs perturbed by the harness are labelled, not
  deleted.

## Consequences
- Numbers are lower than phase 1's headline figure, and more honest. They are directly comparable before/after.
- A single machine cannot show distributed scaling. Scaling experiments are labelled fixed-resource or
  resource-expansion *on one VM*. Multi-machine runs are scripted (`distributed.sh` SSH mode) but not executed.
