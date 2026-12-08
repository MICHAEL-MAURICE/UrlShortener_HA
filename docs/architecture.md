# Architecture

## 1. Topology

Modular monolith with independently deployable hosts ([ADR-0001](adr/0001-modular-monolith-with-independent-hosts.md)).
One solution and one domain/application core produce three production processes. Each has its own image, scaling
policy and failure domain.

```mermaid
flowchart LR
  subgraph Edge["Edge (CloudFront) — local: Edge.Emulator"]
    CF[Cache by exact path<br/>s-maxage ≤ 60 s<br/>viewer-response: private, no-store]
    RTL[(Real-time log<br/>every 302)]
  end
  subgraph Region["Region (×2, active-active reads)"]
    ALB[ALB<br/>requires X-Edge-Auth]
    subgraph RH["Redirect host ×N (stateless)"]
      L1[L1 hot-key cache<br/>5 s, admission ≥3/s]
      RES[LinkResolver<br/>coalescing + bulkhead]
    end
    API[API host ×N]
    W[Analytics worker<br/>+ stream invalidator]
    R[(Redis / Valkey<br/>cache · limiter · pub/sub)]
    D[(DynamoDB<br/>global table replica)]
    K[(Kafka / MSK<br/>click-events)]
  end
  PG[(Aurora PostgreSQL global<br/>control plane + reporting)]
  CF -- miss --> ALB --> RH
  ALB -- /api/* --> API
  RES --> R --> D
  RH -- origin clicks --> K
  RTL -- Kinesis → bridge --> K
  K --> W --> PG
  API --> D & R & PG
  D -- Streams --> W -- tombstones --> R
```

**Local mapping** (docker compose): `edge` = edge emulator; `redirect` ×2; `api`; `worker`; `redis`; `dynamodb`
(DynamoDB Local); `redpanda` (Kafka API); `postgres`; `init` (one-shot); `aspire-dashboard` (OTLP UI).

## 2. Clean Architecture boundaries

```mermaid
flowchart TB
  Hosts["Hosts: Redirect.Host · Api.Host · Analytics.Worker · Init<br/>(ASP.NET Core, composition, HTTP contracts)"]
  SD["ServiceDefaults<br/>(OpenTelemetry, health, forwarded headers, problem details)"]
  Infra["Infrastructure<br/>(DynamoDB, Redis, Npgsql, Kafka, CloudFront, ARC)"]
  App["Application<br/>(use cases + ports; no ASP.NET Core / AWS / Redis / Npgsql / Kafka references)"]
  Dom["Domain<br/>(no package references at all)"]
  Hosts --> SD --> Infra --> App --> Dom
  Hosts --> App
```

The project references enforce the rule: `UrlShortener.Domain.csproj` has no references, and
`UrlShortener.Application.csproj` references only `Microsoft.Extensions.{Options, Logging.Abstractions,
Caching.Memory, Diagnostics.Abstractions}`.

Ports exist only where there is a real second implementation: a production adapter plus a test fake, or two
production adapters.

| Port (Application) | Production adapter | Second implementation |
|---|---|---|
| `ILinkStore` | `DynamoLinkStore` | `InMemoryLinkStore` (unit tests) |
| `ILinkCache` | `RedisLinkCache` (Lua CAS, circuit breaker) | `FakeCache` |
| `IWriteLease` | `ArcWriteLease` (Route 53 ARC) | `DynamoWriteLease` (local emulation), `FakeLease` |
| `IIdAllocator` | `PgIdAllocator` (range blocks) | `FakeAllocator`, `SequenceAllocator` |
| `IEdgeCachePurger` | `EdgePurgeQueue` → CloudFront | → edge emulator, → no-op |
| `IClickPublisher` | `KafkaClickPublisher` (bounded channel) | — (exercised end to end) |
| `IClickSink` / `IStatsReader` | PostgreSQL | `DedupingSink` |
| `IRateLimiter` | `RedisRateLimiter` (+ local fallback) | `FakeLimiter` |

Things deliberately **not** abstracted: `TimeProvider` (BCL), the in-process L1 cache and request coalescer (pure
application logic), and the cache TTL policy.

## 3. Request paths

### 3.1 Redirect

```mermaid
sequenceDiagram
  autonumber
  participant B as Browser
  participant E as Edge (CloudFront)
  participant H as Redirect host
  participant L1 as L1 (in-process)
  participant R as Redis
  participant D as DynamoDB
  B->>E: GET /AbC1234
  alt edge hit (entry younger than its s-maxage)
    E-->>B: 302 Location, Cache-Control: private, no-store
    E-)E: real-time log record (x-edge-request-id) → click
  else edge miss
    E->>H: GET /AbC1234 + X-Edge-Auth, X-Edge-Request-Id, CloudFront-Viewer-Country
    H->>H: syntactic check (malformed ⇒ 404, no I/O)
    H->>L1: get (only keys requested ≥3×/s are admitted)
    alt L1 miss
      H->>R: GET us:l:AbC1234 (50 ms timeout, breaker)
      alt Redis miss
        H->>D: GetItem (eventual) → on miss GetItem(ConsistentRead)
        H->>R: EVAL set-if-not-older(version, value, TTL ≤ remaining life)
      else Redis down
        H->>D: GetItem behind per-instance bulkhead (shed ⇒ 503)
      end
    end
    H->>H: evaluate state + expiry on whatever layer answered
    H-->>E: 302, Cache-Control: public, max-age=0, s-maxage=min(60, remaining)
    E-->>B: 302, Cache-Control rewritten to private, no-store
    E-)E: real-time log record → click (origin does not publish edge traffic)
  end
```

Outcomes:
- Active and unexpired → `302`.
- Missing, expired, disabled, deleted or archived → `404`.
- No authoritative answer possible (store timeout or outage, or store backpressure) → `503` with `Retry-After: 1`.

### 3.2 Creation

```mermaid
sequenceDiagram
  autonumber
  participant C as Client
  participant A as API host
  participant P as PostgreSQL
  participant R as Redis
  participant D as DynamoDB
  C->>A: POST /api/v1/shorten {long_url, custom_alias?, expires_*?}
  A->>P: API key → user, plan (cached 60 s)
  A->>A: validate alias, expiry, URL structure (400)
  A->>P: blocklist (cached, refreshed 60 s) → 403
  A->>R: sliding-window quota (Lua) → 429 + Retry-After
  A->>A: write lease held? (ARC / lease item; cached 2 s; fail closed) → 503 not_write_region
  alt custom alias
    A->>D: PutItem attribute_not_exists(short_code) → 409 on conflict
  else generated
    A->>A: id = next from leased block (prefetch from PostgreSQL)
    A->>A: code = Base62₇(Feistel(id)); skip reserved words
    A->>D: PutItem attribute_not_exists(short_code)
    Note over A,D: lost to an alias ⇒ next id, ≤5 attempts
  end
  A->>R: set-if-not-older(v1) (replaces a cached negative entry)
  A->>R: PUBLISH invalidation (evicts L1 negative entries)
  A->>P: ownership index row (best effort; mapping is authoritative)
  A-->>C: 201 Created, Location: short_url, {short_url, long_url, created_at, expires_at}
```

### 3.3 Analytics

```mermaid
sequenceDiagram
  autonumber
  participant E as Edge log / Redirect host
  participant K as Kafka click-events
  participant W as Worker
  participant P as PostgreSQL
  participant S as Stats API
  E->>E: capture: event_id, code, ts, /24 IP prefix, HMAC visitor hash, UA, referrer, country
  E-)K: bounded buffer → idempotent producer (key = event_id)
  W->>K: poll batch (≤1000 or 250–500 ms)
  W->>W: drop events older than raw retention; enrich country/device/referrer domain
  W->>P: BEGIN; INSERT raw_clicks ON CONFLICT(event_id) DO NOTHING RETURNING event_id
  W->>P: aggregate only inserted rows → click_hourly, click_daily_dim, HLL merge (FOR UPDATE); COMMIT
  W->>K: commit offsets (after DB commit ⇒ replay is harmless)
  W->>P: freshness watermark
  S->>P: aggregates for [from, to] + merged HLL + watermark (owner/admin only)
```

### 3.4 Disable / retire

```mermaid
sequenceDiagram
  autonumber
  participant O as Owner / admin
  participant A as API (write region)
  participant D as DynamoDB (+ global replica)
  participant R as Redis (write region)
  participant H as Redirect hosts (all, via pub/sub)
  participant E as CloudFront
  participant X as Other region: stream invalidator
  O->>A: POST /api/v1/links/{code}/disable
  A->>D: UpdateItem status=Disabled, version=v+1 IF version = v
  A->>R: set-if-not-older(tombstone v+1, 24 h)
  A->>H: PUBLISH {code, v+1, Inactive} → L1 installs tombstone
  A-)E: purge /code (batched, retried until EdgeMaxTtl elapses)
  D-)X: replicated MODIFY in the other region's stream
  X->>X: regional Redis tombstone + regional PUBLISH
```

## 4. Key design decisions

| Decision | Record |
|---|---|
| Modular monolith, three independently scaled hosts | [ADR-0001](adr/0001-modular-monolith-with-independent-hosts.md) |
| DynamoDB for mappings, Aurora PostgreSQL for control plane and reporting | [ADR-0002](adr/0002-storage-dynamodb-mappings-sql-control-plane.md) |
| Range allocation + keyed permutation, 7-char codes | [ADR-0003](adr/0003-id-generation-range-allocation.md) |
| Primary write region with fail-closed lease (ARC) | [ADR-0004](adr/0004-primary-write-region-fenced-failover.md) |
| 302 always; edge caching with independent browser policy and log-based capture | [ADR-0005](adr/0005-redirect-caching-and-click-capture.md) |
| Kafka + idempotent aggregation in SQL, HLL uniques | [ADR-0006](adr/0006-analytics-pipeline.md) |
| AWS as deployment target | [ADR-0007](adr/0007-deployment-target-aws.md) |
