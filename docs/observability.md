# Observability, SLOs and alerting

## 1. SLOs (production design targets — not measured in a representative deployment)

### Availability: 99.9 % monthly for redirects

| | Definition |
|---|---|
| **SLI** | good redirect responses ÷ valid redirect requests, per calendar month |
| **Valid requests** | every `GET`/`HEAD` on the redirect behavior (`/{code}`) that reaches CloudFront and is not blocked by WAF. Malformed codes and requests for unknown, expired or retired links are **valid**: the correct answer is `404`, which counts as good. Expect them as ~1–3 % of traffic: typos, scanners, expired campaigns. |
| **Good** | `302` with the correct `Location`, or `404` for a link that is not servable, delivered within 1 s. Correctness is checked by synthetic canaries. |
| **Bad** | any 5xx (including our own `503`), CloudFront origin errors and timeouts, responses slower than 1 s, and wrong answers detected by canaries |
| **Excluded** | WAF-blocked (`403`) and rate-limited requests (deliberate); `/api/*` (separate, internal SLO) |
| **Measurement boundary** | from CloudFront receiving the request to CloudFront sending the last byte (`time-taken` in real-time logs). Client networks, DNS resolution at the client and TLS to the client are outside. |
| **Error budget** | 0.1 % of ~104 × 10⁹ requests/month ≈ **104M failed requests**, ≈ 43.2 min of total outage |
| **Burn-rate alerts** | page at 14.4× burn over 1 h and 5 min (2 % of the budget in an hour); ticket at 6× over 6 h |

### Latency: p95 < 100 ms (p99 reported separately)

| | Definition |
|---|---|
| **Traffic mix** | as in [capacity §1](capacity-and-cost.md): 100:1, Zipf(1.0) popularity, ~2 % 404s, edge hits ≥ 50 % |
| **Primary SLI** | CloudFront `time-taken` for redirect-behavior requests, all regions, 5-minute windows. **Target p95 < 100 ms. p99 target < 250 ms, reported separately and not part of the SLO.** |
| **Supporting measurements** | ALB `TargetResponseTime` (origin incl. LB); app histogram `urlshortener.redirect.duration` (server processing only); CloudWatch Synthetics canaries from 6 locations (black box incl. DNS and TLS) |

### Measured vs target

| Measurement | Where | Result | Status |
|---|---|---|---|
| Client-observed latency, edge emulator, mixed 100:1 warm | local, 64 VUs | p95 9.7 ms, p99 17.8 ms | **measured locally** (one VM, all components co-located) |
| Client-observed latency, origin only, mixed 100:1 cold | local | p95 17.1 ms, p99 34.3 ms | measured locally |
| Server-side processing (`redirect.duration`) | local | p50 ≤ 0.25 ms, p95 ≤ 5 ms, p99 ≤ 25 ms (histogram bucket bounds) | measured locally |
| Availability 99.9 %; p95 < 100 ms globally | production | — | **design target, not measured** |

## 2. Telemetry

- **Logs**: JSON to stdout (`AddJsonConsole`, UTC timestamps), plus OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.
- **Traces**: OpenTelemetry for ASP.NET Core and HttpClient, plus the `UrlShortener` activity source.
  - Sampling is parent-based ratio: `Telemetry:TraceSampleRatio` is 0.05 for redirect by default, 0.01 in production
    Terraform, and 1.0 locally.
  - `/healthz` and `/metrics` are excluded.
- **Metrics**: Meter `UrlShortener`, plus ASP.NET Core, HttpClient and .NET runtime instruments.
  - Exposed in Prometheus format at `/metrics` on every host.
  - Exported over OTLP to the ADOT collector sidecar (production: CloudWatch EMF + X-Ray) or to the Aspire dashboard
    (local: http://localhost:18888).
- **Health**:
  - `/healthz/live`: process up.
  - `/healthz/ready`: dependencies. The redirect host needs DynamoDB, and Redis down reports `Degraded` but stays 200.
    The API needs DynamoDB and PostgreSQL. The worker needs PostgreSQL and a healthy consumer.
  - Distroless containers probe themselves with `dotnet app.dll --probe`.

### Custom instruments (low-cardinality tags only)

| Instrument | Tags | Use |
|---|---|---|
| `urlshortener.redirect.requests` | outcome (redirect/notfound/unavailable), layer (local/redis/store/none) | availability, 404 rate, **hit rate by cache layer** |
| `urlshortener.redirect.duration` (ms histogram) | outcome | origin p50/p95/p99 |
| `urlshortener.cache.lookups` | layer, result (hit/miss/error) | Redis hit ratio and error rate |
| `urlshortener.cache.coalesced`, `cache.hot_key_admissions` | | stampede protection, viral detection |
| `urlshortener.datastore.duration` (ms) | op | **datastore latency** |
| `urlshortener.datastore.bulkhead_rejections` | | backpressure during cache bypass |
| `urlshortener.links.created` | kind, plan | create rate |
| `urlshortener.links.alias_conflicts`, `links.code_collisions`, `links.reserved_skips` | | namespace health |
| `urlshortener.links.retired`, `links.index_failures` | status | lifecycle, SQL index drift |
| `urlshortener.quota.rejections` | plan | **429 rate** |
| `urlshortener.abuse.blocks` | reason (blocklist, non_public_host, credentials_in_url, redirect_loop) | **abuse blocks** |
| `urlshortener.abuse.reports` | reason | report queue intake |
| `urlshortener.clicks.published` / `clicks.dropped{reason=buffer_full\|producer_queue_full\|delivery_failed}` / `clicks.degraded` / `clicks.buffer_depth` | | **analytics loss** at capture (`producer_queue_full`: broker unreachable longer than the producer buffer, ADR-0011) |
| `urlshortener.analytics.events{result=inserted\|duplicate\|late_dropped\|poison}` | | dedupe, late or poison events |
| `urlshortener.analytics.consumer_lag` | | **analytics lag** (autoscaling input) |
| `urlshortener.analytics.batch.duration` | | worker health |
| `urlshortener.edge.purges{result}`, `edge.purge.delay` | | **invalidation delay** at the edge |
| `urlshortener.invalidation.lag`, `invalidations.received{source}` | | stream invalidator delay (cross-region) |
| `urlshortener.id_allocator.slot_used_ratio`, `id_allocator.block_remaining` | | ID exhaustion |

AWS-native signals:

| Signal | Source |
|---|---|
| CloudFront hit ratio, 4xx/5xx rates, origin latency | CloudFront additional metrics |
| DynamoDB `ReplicationLatency`, `ThrottledRequests`, `SuccessfulRequestLatency` | DynamoDB |
| **Partition hot spots** | DynamoDB Contributor Insights (enabled in Terraform) |
| Redis `EngineCPUUtilization`, `DatabaseMemoryUsagePercentage`, `Evictions` | ElastiCache |
| Aurora `AuroraGlobalDBReplicationLag` | RDS |
| MSK `SumOffsetLag`, Kinesis `IteratorAgeMilliseconds` | MSK, Kinesis |
| WAF blocked requests per rule | WAF |

## 3. Dashboards

1. **Redirect SLO**:
   - error-budget remaining and burn rate;
   - CloudFront requests, 5xx rate and `time-taken` p50/p95/p99 by region;
   - 404 share;
   - ALB p95/p99 and target 5xx per region.
2. **Cache layers**:
   - edge hit ratio;
   - L1 / Redis / store share of origin redirects (`redirect.requests` by layer);
   - Redis hit ratio and errors;
   - coalesced lookups;
   - bulkhead rejections;
   - Redis memory and evictions.
3. **Datastore and replication**:
   - DynamoDB latency, throttles, consumed capacity;
   - `ReplicationLatency` p99;
   - Contributor Insights top keys;
   - Aurora replication lag;
   - `invalidation.lag`.
4. **Write path and abuse**:
   - creates by plan and kind;
   - 4xx by code;
   - quota rejections;
   - abuse blocks by reason;
   - open abuse reports;
   - alias conflicts and code collisions;
   - ID slot usage;
   - write-lease state per region.
5. **Analytics**:
   - capture dropped/degraded vs published;
   - Kinesis iterator age;
   - bridge DLQ depth;
   - consumer lag;
   - freshness (`now − data_through`);
   - events inserted vs duplicate vs late.

## 4. Alerts

| Alert | Condition | Severity |
|---|---|---|
| Redirect error budget fast burn | 14.4× burn over 1 h **and** 5 min | page |
| Redirect error budget slow burn | 6× over 6 h | ticket |
| Edge p95 latency | > 100 ms for 15 min | page |
| Edge p99 latency | > 250 ms for 15 min | ticket |
| Origin 5xx (Terraform `origin-5xx`) | > 50/min for 3 min in a region | page |
| Origin p99 (Terraform `redirect-p99`) | ALB p99 > 100 ms for 10 min | ticket |
| 404 rate anomaly | > 10 % of redirects for 15 min (bad deploy, mass disable, or scan) | ticket |
| 429 rate | > 5 % of creates for 15 min | ticket |
| Redis unavailable | breaker open, or `cache.lookups{result=error}` > 1 % for 5 min | page |
| Bulkhead rejections | > 0.1 % of redirects for 5 min | page |
| DynamoDB replication latency (Terraform) | p99 > 5 s for 5 min | page |
| DynamoDB throttles | > 0 for 5 min | ticket |
| Stream invalidator | `invalidation.lag` > 30 s, or no leader for 60 s | page |
| Edge purge failures | `edge.purges{result=gave_up_ttl_bound}` > 0 | page |
| Analytics loss | `clicks.dropped` > 0.1 % of published over 15 min; bridge DLQ > 0 | ticket |
| Analytics freshness | `now − data_through` > 5 min for 10 min | ticket |
| Analytics consumer lag | > 5M events, or growing for 30 min | ticket |
| ID slot usage | `slot_used_ratio` > 0.7 | ticket |
| Write lease | no region holds it, or both | page |
| Abuse spike | `abuse.blocks` 5× baseline for 15 min | ticket |

## 5. Telemetry hygiene

- **Never emitted**: destination URLs (not logged; the `Location` header is not recorded on spans), API keys (only
  SHA-256 hashes exist in SQL), raw client IPs (only /24 or /48 prefixes and keyed hashes reach the stream), query
  strings, request bodies.
- **Metric tags** never include short codes, URLs, IPs or user ids, which keeps cardinality bounded.
- **Short codes** appear in the `url.path` span attribute (span names use the route template `GET /{shortCode}`) and
  in occasional warning logs. They are needed for incident triage, and they are public identifiers.
- **Secrets** come from environment and Secrets Manager (ECS secrets), never from config files in images. The local
  compose secrets are marked `local-only`.
