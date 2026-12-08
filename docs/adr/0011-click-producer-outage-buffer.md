# ADR-0011: The click producer rides out broker outages of a few minutes, with bounded memory

**Status:** accepted (phase 2 follow-up, 2026-12-07). Amends ADR-0005 (click capture) and the "not decided" note in
ADR-0010.

## Context (measured; performance-report §11.5, §11.7)

- Click capture is a non-blocking `TryWrite` into a bounded channel. A background loop hands events to librdkafka,
  and redirects never wait for analytics (ADR-0005).
- librdkafka retried each message for `Kafka:MessageTimeoutMs` = **30 s** and then dropped it as
  `delivery_failed`. So any broker outage longer than ~30 s lost every click produced during it.
- Fault injection at 2,000 rps (origin path, mixed 100:1):
  - host A, 30 s outage: ≈ 67k events lost (rate × window estimate);
  - host C, exact database reconciliation: **21,405** lost in a 30 s outage and **194,766** in a 120 s outage.
- Redirect availability was unaffected in every run.

## Decision

1. **`MessageTimeoutMs` = 300 s.** A broker restart, a rolling MSK patch, or a short network partition no longer
   loses clicks.
2. **Explicit bounds on the producer queue.**
   - `Kafka:QueueBufferingMaxMessages` = 200,000 (the previous hard-coded value, now configurable).
   - `Kafka:QueueBufferingMaxKbytes` = 65,536.
   - Whichever bound is reached first applies. Once the queue is full, new clicks are dropped and counted as
     `clicks.dropped{reason=producer_queue_full}`. Redirects still never wait.
3. **Late clicks are kept.** The worker drops only events older than the raw-retention window (30 days), so clicks
   delivered minutes late are aggregated into the right hour. Event ids make redelivery idempotent.

## Consequences (measured on host C, same load)

- **Loss:** 30 s outage 21,405 → **0**; 120 s outage 194,766 → **0**.
- **Beyond the buffer:** a 240 s outage lost **92,394** clicks once each replica's 200k queue was full (~200 s at
  ~990 clicks/s per replica). The drop counter matched the loss exactly.
- **Memory:** ~0.66–0.9 KB of process memory per buffered click, so ~130–175 MB per process at the cap. In the 240 s
  run, redirect memory (2 replicas) plateaued at 770–779 MB and returned to ~550 MB after the flush. The ECS task
  size is 4 GB.
- **Coverage:** the outage that can be covered is `QueueBufferingMaxMessages ÷ clicks/s per process`. Size it per
  deployment.
  - Edge hits reach Kafka through the CloudFront-log bridge, not the redirect tasks, so per-task rates in
    production are lower than in this local test.
- **Freshness:** after an outage, aggregates catch up as soon as the producer flushes (up to ~11k events/s per
  replica observed).
- **Unchanged:** a process crash still loses what is buffered (at most once). Spilling to local disk was considered
  and not implemented.
- **Alerting:** the existing "analytics loss" alert on `clicks.dropped` (observability.md) covers the new
  `producer_queue_full` reason.
