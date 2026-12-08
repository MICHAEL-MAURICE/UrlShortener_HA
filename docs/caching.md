# Caching, invalidation and stale windows

## 1. Layers

| Layer | Key | Stores | Lifetime | Who writes |
|---|---|---|---|---|
| Browser | — | nothing (`Cache-Control: private, no-store`) | — | — |
| Edge (CloudFront / emulator) | exact path, case-sensitive; no query, header or cookie in the key | the 302 | `s-maxage` = min(`Cache:EdgeMaxTtl` 60 s, remaining link lifetime); `max_ttl = 60` in the cache policy | CloudFront on a miss |
| L1, per redirect process | `code` (ordinal) | `CachedLink {version, state, url, expires_at}` | Active: min(5 s, remaining life). Missing: 1 s. Inactive: 5 s. Bounded to 100k entries. | resolver (hot keys only) and invalidation subscriber |
| Redis (regional) | `{prefix}l:{code}` | `v\|state\|expiresMs\|url` | Active: min(15 min ± 10 %, remaining). Missing: 30 s ± 10 %. Inactive: 24 h ± 10 %. | resolver fills, create, retire, stream invalidator |
| DynamoDB (source of truth) | `short_code` | mapping item | forever (tombstones included) | API |

**Case behavior**: codes are case-sensitive Base62 (plus `-` and `_` for aliases), and the exact string is the key
at every layer:
- the ASP.NET Core route value preserves case;
- the CloudFront cache key is the path, which is case-sensitive;
- the Redis key and the DynamoDB key use the string as-is.

Reserved words are matched case-insensitively. Verified by `Case_is_preserved_end_to_end` (unit) and the
smoke-test check that the lower-cased alias is a different (missing) code.

## 2. Policy precedence (`CacheTtlPolicy`)

1. The remaining link lifetime caps every positive TTL at every layer, including `s-maxage` at the edge. No layer can
   serve past `expires_at`.
2. Expired or inactive entries get the inactive TTL; they are terminal.
3. Authoritative misses get the short negative TTL.
4. Otherwise the layer's positive TTL, with ±10 % jitter (Redis only) to avoid synchronized expiry.

Independently of TTLs, **every serve re-evaluates state and expiry** from the entry (`LinkResolver.Evaluate`).
Tests: `Expiry_is_enforced_on_the_redis_path`, `Expiry_is_enforced_on_the_in_process_path`,
`Expired_link_stops_redirecting_on_cached_paths`, and smoke §4 for the edge.

## 3. Cache-aside with version fencing

All Redis writes use one Lua script:

```lua
-- KEYS[1] = l:{code}; ARGV = new version, value, ttl ms
local cur = redis.call('GET', KEYS[1])
if cur then local v = tonumber(string.sub(cur, 1, string.find(cur, '|', 1, true) - 1))
  if v and v > tonumber(ARGV[1]) then return 0 end end   -- never replace a newer state
redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3]); return 1
```

L1 applies the same rule under a striped lock.

| Version | Meaning |
|---|---|
| 0 | Missing (negative entry) |
| 1 | Freshly created |
| n + 1 | Each lifecycle change |

### Concurrent fills during a disable

```mermaid
sequenceDiagram
  participant H as Redirect host (fill in flight)
  participant D as DynamoDB
  participant R as Redis
  participant A as API (disable)
  H->>D: GetItem → Active v1 (read before the disable)
  A->>D: UpdateItem → Disabled v2
  A->>R: set-if-not-older(I v2, 24 h) ✔
  A-)H: PUBLISH (code, v2, Inactive) → L1 tombstone v2
  H->>R: set-if-not-older(A v1) ✘ rejected: 2 > 1
  H->>H: L1 admit(A v1) ✘ rejected: tombstone v2 present
  Note over H: The in-flight request itself may still answer 302 (it read before the disable).<br/>Every later request sees v2.
```

Tests: `A_stale_fill_cannot_overwrite_a_disable_tombstone` (unit) and
`Stale_cache_fill_cannot_resurrect_a_disabled_link_in_redis` (real Redis).

## 4. Negative caching and newly created links

- **Edge**: none. 404 and 503 are `no-store`, and the CloudFront `error_caching_min_ttl` is 0.
- **Redis**: an authoritative miss (eventually consistent read followed by a strongly consistent re-read) is cached
  as version 0 for 30 s. Malformed codes never reach Redis.
- **L1**: misses are only admitted for hot keys, for 1 s.

A link created after a cached miss is served at once:
1. Creation writes version 1 to Redis, which beats version 0.
2. It publishes an activation that evicts L1.
3. In other regions the stream invalidator does the same when the replicated `INSERT` arrives.

Test: `New_alias_is_served_immediately_after_a_cached_miss`.

**Abuse bound**: a flood of random codes costs at most one store read per code per 30 s per region. The keys expire
first under memory pressure (`maxmemory-policy volatile-ttl`), so long-lived tombstones survive. WAF rate rules
cap per-IP floods before they reach the origin.

## 5. Hot keys and request coalescing

- **Admission**: a key enters L1 only after `Cache:HotKeyThreshold` (3) requests within `HotKeyWindow` (1 s). The
  frequency tracker is capped at 200k keys and reset every window, so scans cannot evict the hot set.
- **Coalescing**: concurrent misses for one key in one process share a single Redis/DynamoDB round trip
  (`RequestCoalescer`). In the unit test, 200 concurrent cold requests with Redis down produce ≤ 2 store reads.
  CloudFront collapses requests at the edge, and Origin Shield adds one more collapse point.
- **Viral link**: edge hits about 100 % (measured locally: 99.3 % cold, 100 % warm). Behind the edge, L1 served
  96 % of the viral run's origin requests ([verification](verification.md)).

## 6. Invalidation channels

| Channel | Scope | Latency | Failure behavior |
|---|---|---|---|
| Redis tombstone written by the API | write region | synchronous | If Redis is down, nothing reads it either; see "Redis recovery" below |
| Redis pub/sub `{prefix}invalidations` → every L1 | write region | ms | Missed messages are bounded by the L1 TTL (5 s). L1 is cleared on reconnect. |
| DynamoDB Streams → `StreamInvalidator` (one leader per region) | every region, including the write region | replication lag (~1 s) + poll (0.5 s) | If the invalidator is down, bounded by the Redis positive TTL (15 min). `urlshortener.invalidation.lag` alert at > 30 s. |
| Edge purge (`EdgePurgeQueue` → CloudFront `CreateInvalidation`) | global | measured locally 0.33–0.36 s; CloudFront typically seconds | Retried with backoff until `EdgeMaxTtl` has elapsed, then abandoned (the TTL has already bounded it). Counted as `gave_up_ttl_bound`. |

## 7. Stale windows

Maximum time a disabled link can still redirect:

| Where | Normal | Hard bound | Basis |
|---|---|---|---|
| Origin, write region | 0 (next request) | L1 TTL 5 s if pub/sub is lost | measured: integration and smoke tests |
| Origin, other region | replication lag + 0.5 s | Redis positive TTL 15 min if the invalidator is down (alerted) | integration test `Replicated_disable_reaches_regional_redis_and_L1_via_the_stream` |
| Edge | purge latency (0.33 s locally) | **60 s** (`s-maxage ≤ EdgeMaxTtl`, cache policy `max_ttl`) | smoke §5. A request issued right after the disable call can still be an edge hit; observed once (`Age: 5`). |
| Browser | 0 | 0 (`no-store`) | smoke §3 |

**Defined maximum stale window: 60 s** at the edge. Everything behind the edge converges faster, except during a
stream-invalidator outage, which pages within 30 s.

**Purge-failure policy**: purges are batched every 250 ms (CloudFront accepts up to 3000 paths each) and retried at
0.5 s, 1 s, 2 s, … until 60 s after the disable. If every purge fails, the window is still 60 s, because no edge copy
may live longer than that. Repeated failures (`urlshortener.edge.purges{result="gave_up_ttl_bound"}`) page the
on-call engineer, because they also mean the safety margin is gone.

**Delayed replication cannot reactivate a link**:
- Retirement is terminal, and fills are version-fenced.
- A lagging replica can only deliver an *older* version, which every layer rejects.
- Inactive tombstones live 24 h in Redis, far longer than any replication lag. After that, a fill re-reads the
  replica, which by then holds the retired state.
- There is no API to re-enable a link.

**Redis recovery**: if Redis was unavailable while links were retired, positive entries written before the outage
could survive in Redis for up to 15 min after it returns. Runbook step: flush the link keys of the affected region
(`SCAN us:l:* | DEL`). The cluster holds only cache, limiter and lock data, so this is safe; the next reads refill
from DynamoDB. A replaced ElastiCache node starts empty anyway.

## 8. Edge contract (summary of ADR-0005)

- The origin grants `s-maxage` only to requests carrying the secret `X-Edge-Auth` header, which the ALB also
  requires. Direct requests always get `private, no-store`.
- The viewer-response function rewrites any 3xx to `private, no-store` for the browser. Browser and edge policy are
  configured and verified independently (smoke §3, integration test
  `Redirect_is_302_with_independent_browser_and_edge_cache_policies`).
- Every edge-served 302 (hit or miss) is logged once, with `event_id = x-edge-request-id`. The origin skips
  publishing edge traffic, and the worker dedupes by `event_id`. Smoke §6 asserts 20 edge + 5 origin = 25.
