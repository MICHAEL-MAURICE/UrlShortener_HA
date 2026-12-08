# ADR-0010: Every request-path dependency call has its own deadline

**Status:** accepted (phase 2). Complements ADR-0005 (caching and click capture).

## Context (measured; see results/chaos/)

Phase-2 chaos experiments injected faults at 2,000 rps (origin path, mixed 100:1).

- **Redis network partition** (packets dropped, so no TCP reset): every redirect succeeded. Redirect reads and the
  rate limiter go through Polly pipelines (50 ms and 250 ms, each with a circuit breaker), and reads fall back to
  DynamoDB.
- **Creates were the exception.** 1,368 of 1,803 creates in one run, and 524 in the rerun, exceeded the client's
  3 s timeout, although the mapping had already been written.
- **Cause.** The L1-invalidation `PUBLISH` after a write called the multiplexer directly, so it waited for
  StackExchange.Redis's own async timeout (5 s). `redis-down` showed the same pattern: 630 create timeouts.

An unbounded wait on a best-effort side effect turned a dependency failure into a user-visible failure of an
operation that had succeeded.

## Decision

1. **Every Redis call on a request path goes through `RedisResilience`.** The reads, the cache fills, the rate
   limiter and the invalidation publish each have an explicit timeout and a circuit breaker. There are no direct
   `IConnectionMultiplexer` calls on request paths. Background loops (the subscriber, the stream invalidator) may
   wait longer, but must not hold a request.
2. **A best-effort side effect fails fast and is swallowed by its caller.** The publish is best effort: a lost
   invalidation leaves L1 stale for at most the L1 TTL (5 s), the bound documented in caching.md. So a 50 ms
   deadline is enough, and failures are logged, not surfaced.
3. **Regression test** with a stub multiplexer whose `PUBLISH` never completes (`InvalidationPublisherTests`).

## Consequences

- During a Redis partition, a create costs at most ~50 ms extra instead of 5 s. The before/after measurement is in
  §11.3 of the performance report.
- When Redis is slow but alive (> 50 ms per `PUBLISH`), invalidations are dropped rather than delayed. The
  staleness bound does not change.
- **Not decided here (recorded in §11 of the report):**
  - **L1 flush on reconnect.** The L1 clear on Redis reconnect causes a 2 s burst of cache misses. That produced
    503s against DynamoDB Local's ~2.5k reads/s cap.
  - **Click loss during a Kafka outage.** The producer dropped click events after 30 s (`Kafka:MessageTimeoutMs`),
    which lost ≈ 67k events in a 30 s broker outage. **Since decided in ADR-0011** (300 s with bounded memory).

  The L1 flush remains a deliberate trade-off (staleness). Deferring it until the breaker closes was measured
  afterwards and gave no benefit (report §11.4).
