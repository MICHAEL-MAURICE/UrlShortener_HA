# Failure modes, RTO/RPO, failover and restore runbook

## 1. Recovery objectives (design targets)

| Data / capability | RTO | RPO | Mechanism |
|---|---|---|---|
| Redirects (cached keys) | 0 | — | Edge keeps serving cached 302s for ≤ 60 s per key; other region unaffected |
| Redirects (uncached), region loss | **≤ 2 min** | — | Route 53 health check (10 s × 3) removes the region from `origin.<domain>`; record TTL 60 s |
| Link creation / lifecycle, region loss | **≤ 15 min** (operator-initiated) | mappings: DynamoDB replication lag at failure, typically < 1 s (alarm > 5 s); SQL: Aurora Global lag, typically < 1 s | Aurora global failover, then ARC flip with promotion delay |
| Mappings, data corruption or operator error | ≤ 4 h | 1 s within 35 days | DynamoDB PITR restore to a new table, then reconcile |
| SQL control plane, corruption | ≤ 4 h | ≤ 5 min (PITR) | Aurora PITR / backtrack |
| Analytics, region loss | ≤ 30 min | seconds to minutes of clicks: unreplicated MSK data, in-process buffers, edge logs while the Kinesis stream's region is down | Workers start in the new primary; MSK Replicator copies; replay window 7 days |
| Analytics, reporting-store corruption | ≤ 8 h | 0 for the last 7 days (Kafka replay), aggregates from backups before that | Restore Aurora, rewind the consumer group (idempotent), replay |
| Redis | seconds (replica promotion) | n/a (cache) | Multi-AZ automatic failover |

## 2. Failure modes and behavior

| Failure | Redirect behavior | Write behavior | Analytics | Verified |
|---|---|---|---|---|
| **Cold caches** (deploy, flush) | L1/Redis miss → DynamoDB. Coalescing collapses concurrent misses per key. | — | — | load test `cold` runs: 0 errors; 1 store read per link |
| **Single Redis node** | ElastiCache promotes a replica in seconds. During it: 50 ms timeouts → circuit breaker (≥ 50 % failures over 10 calls/10 s opens for 5 s) → DynamoDB behind the bulkhead | quota limiter falls back to per-instance windows | — | unit + integration (`Redis_outage_keeps_redirects_working…`) |
| **Redis outage** | Correct 302/404 from DynamoDB. Readiness `Degraded` (still 200). Per-instance bulkhead (128 concurrent reads, 50 ms queue) sheds overflow as **503**, never 404. | creates work (limiter fallback); retire still works (tombstone write skipped) — **run the Redis recovery flush afterwards** | — | smoke §9 (container stopped), integration |
| **DynamoDB unavailable / throttled in a region** | Cached keys keep working. Misses → **503** (`Retry-After: 1`), never 404. Readiness fails, so Route 53 drains the region and the other region serves. | 503 `store_unavailable` | — | integration `Mapping_store_and_redis_outage_is_503_never_404` |
| **Region loss** | Edge serves cached keys; health checks shift misses to the surviving region in ≤ 2 min. Surviving region autoscales to 100 %. | Unavailable until failover (runbook A); the old region's hosts fail closed within 5 s if isolated | Edge logs lost while the Kinesis stream's region is down | lease fencing: integration `Region_without_the_write_lease_refuses_writes…`; failover itself requires AWS |
| **Replication lag spike** | Other region may serve a just-disabled link up to the lag + 0.5 s, and may 404 a just-created alias | — | — | stream invalidator integration test (lag only simulated) |
| **ID allocation failure** (Aurora down) | none | Hosts continue from the in-memory block (≤ 1,000 IDs, prefetched at 20 %), then generated creates return **503 `id_allocation_unavailable`**. Aliases keep working (no ID needed). | — | integration `Id_allocator_outage_fails_creation_with_503_but_aliases…` |
| **Write lease unreadable** (ARC unreachable) | none | cached answer for ≤ 5 s, then fail closed (503) | — | unit (`FakeLease`), integration (fenced region) |
| **Queue backlog** (Kafka/worker slow) | none: capture is a non-blocking `TryWrite` | — | Freshness degrades (`freshness.lag_seconds` is honest). Workers autoscale on lag. Buffers full → drop + count. | measured: 84 s freshness under co-located load; 285k backlog drained in 27 s |
| **Kafka unavailable** | none | — | librdkafka buffers and retries for 5 min (`Kafka:MessageTimeoutMs`, ADR-0011), bounded at 200k messages / 64 MiB per process; beyond that new clicks are dropped and counted (`producer_queue_full`, then `delivery_failed`) | fault-injected locally at 2k rps: redirects unaffected in all runs; 30 s and 120 s broker stops lost **0** clicks; a 240 s stop lost 92,394, exactly the counted drops (performance-report §11.5) |
| **Analytics overload at capture** | none | — | > 80 % buffer fill → UA/referrer shed (`degraded=true`); 100 % → drop + count | unit (`Degraded_capture_sheds_ua_and_referrer`) |
| **Viral link** | Edge ~100 % hits; L1 at origin; Redis/DynamoDB untouched | — | events spread over all partitions (`event_id` key); workers scale on lag | load test viral runs |
| **Stale cache fill during disable** | rejected by version fencing | — | — | unit + integration |
| **Worker crash mid-batch** | — | — | uncommitted batch redelivered; `event_id` dedupe makes it a no-op | integration replay test; smoke §7 (full rewind) |

Timeouts and retry budgets on the redirect path:

| Hop | Timeout | Retries |
|---|---|---|
| Redis | 50 ms | 0 (breaker) |
| DynamoDB | 150 ms per attempt (production) | 1 retry, Standard retry mode (client-side token bucket = retry budget) |
| Total lookup budget | 400 ms | — |
| Bulkhead queue | 50 ms | — |

The edge origin read timeout is 5 s; CloudFront retries a failed origin connection once.

## 3. Runbooks

### A. Region failover (write primary us-east-1 → us-west-2)

Trigger: us-east-1 is unhealthy for > 5 min (edge 5xx alarm, ALB health, AWS Health event) or AWS reports a
regional impairment. Decision by the incident commander; failover is not automatic, because RPO > 0 for aliases.

1. **Freeze writes**: turn `write-primary-us-east-1` OFF in ARC (works even if us-east-1 is down):
   ```bash
   aws route53-recovery-cluster update-routing-control-state --routing-control-arn <arn-us-east-1> --routing-control-state Off --endpoint-url <one ARC cluster endpoint> --region <its region>
   ```
   Old-region hosts that can still read ARC stop writing within 2 s; isolated ones within 5 s (fail closed).
2. **Promote SQL**: Aurora global database failover to us-west-2. Use managed "switchover" (RPO 0) if us-east-1 is
   reachable; otherwise "failover" with `--allow-data-loss`:
   ```bash
   aws rds failover-global-cluster --global-cluster-identifier urlshortener-prod-control --target-db-cluster-identifier <us-west-2 cluster arn> --allow-data-loss
   ```
3. **Bump the epoch** in the new region (drives the allocator's one-time gap):
   ```bash
   aws dynamodb update-item --region us-west-2 --table-name urlshortener-prod-url-mappings --key '{"short_code":{"S":"~write-lease"}}' --update-expression 'SET holder=:h, epoch=epoch+:one, since=:s' --expression-attribute-values '{":h":{"S":"us-west-2"},":one":{"N":"1"},":s":{"S":"<now ISO>"}}'
   ```
   Locally the same drill is `docker compose run --rm init move-lease <region>`.
4. **Wait at least `PromotionDelay` (10 s) after step 1**, then turn `write-primary-us-west-2` ON. The
   `write-origin.<domain>` failover record follows the routing control, and CloudFront `/api/*` follows the record.
5. **Analytics**: scale the us-west-2 worker service up (`Kafka__ConsumerEnabled=true` via a task-definition
   revision), and point the CloudFront real-time log config at the us-west-2 Kinesis stream (apply Terraform with
   `primary_region=us-west-2`).
6. **Verify**: create (201) and disable (200) through the edge; `slot_used_ratio` jumped by the gap; error-budget
   burn has stopped.
7. **Reconcile after us-east-1 returns**:
   - Scan DynamoDB Streams or a PITR export for keys whose `created_region` changed, or that were written in both
     regions inside the failure window. Only aliases can be affected; generated codes come from disjoint slots.
   - Notify affected owners; restore the losing mapping under a new alias if needed.
   - Re-run the SQL ownership-index reconciliation (below).
   - *This reconciliation is a documented procedure, not an implemented job in this repository.*
8. **Failback** later as a planned switchover (RPO 0): repeat steps 1–4 in the other direction.

### B. Redis outage / recovery
1. Expect: `cache.lookups{result=error}` up, breaker open, readiness `Degraded`, DynamoDB reads up. Watch bulkhead
   rejections. If they are non-zero, scale redirect tasks out (more bulkhead slots) and check DynamoDB throttles.
2. After recovery: if any link was retired during the outage (`links.retired` > 0 in the window), flush link keys in
   that region. Inactive tombstones are re-created by the next reads.
   ```bash
   redis-cli -c --tls -h <configuration endpoint> --scan --pattern 'us:l:*' | xargs -n 500 redis-cli -c --tls -h <configuration endpoint> DEL
   ```

### C. Mass abuse takedown
1. Disable each link with an admin key. Each disable is terminal, idempotent, propagates in ≤ 60 s to the edge, and
   resolves its reports.
   ```bash
   curl -X POST https://<domain>/api/v1/links/<code>/disable -H 'authorization: Bearer <admin key>' -d '{"reason":"phishing"}'
   ```
2. If the destination domain is the problem, insert it into `blocked_domains`. New creates are blocked within 60 s
   (the blocklist refresh interval).
3. For a destination-wide takedown of existing links, query `links` by owner or destination via the archive or an
   export, and batch the disable calls. CloudFront invalidations are batched automatically (≤ 3000 paths each).

### D. Restore mappings from PITR (corruption / bad bulk change)
1. `aws dynamodb restore-table-to-point-in-time --source-table-name … --target-table-name …-restore --restore-date-time <T>`.
2. Diff the restored table against the live one for the affected key range. Apply corrections with conditional
   `UpdateItem` calls (version + 1) **without ever re-activating a retired item**: retirement wins.
3. Flush Redis link keys and invalidate the edge (`/*`) if many keys changed.

### E. Analytics replay (bad worker deploy, reporting-store restore)
1. Stop workers: scale the service to 0. Locally: `docker compose stop worker`.
2. Rewind the consumer group to the incident start (or the start of the topic):
   ```bash
   docker compose exec redpanda rpk group seek analytics-aggregator --to start
   ```
   MSK: `kafka-consumer-groups --reset-offsets --to-datetime …`.
3. Start workers. Events already applied are skipped by `event_id`; this is measured in smoke §7 (totals
   unchanged after a full rewind).
4. Events older than raw retention minus 1 h are dropped as `late_dropped`, because their dedupe keys may be gone. To
   rebuild older aggregates, restore the reporting store from backup instead.

### F. SQL ownership-index drift
`links.index_failures` > 0 means a mapping exists without its SQL index row. Repair: export DynamoDB (S3 export),
then `INSERT … ON CONFLICT DO NOTHING` into `links`. Authorization is unaffected, because the mapping's `user_id`
is authoritative. *Procedure only; not implemented as a job.*

## 4. Drills you can run locally

| Drill | Command | Expected |
|---|---|---|
| Redis outage | `docker compose stop redis`, then `curl -i localhost:8081/<code>`, then `docker compose start redis` | 302 throughout; readiness 200 `Degraded` |
| DynamoDB outage | `docker compose stop dynamodb`; request an uncached code on :8081 | `503` + `Retry-After: 1` (cached keys still 302) |
| Lease moved away | `docker compose run --rm init move-lease us-west-2`; `POST /api/v1/shorten` | `503 not_write_region` within the 2 s cache TTL; move it back with `move-lease local-1` (the allocator applies its gap) |
| Worker crash + replay | smoke §7 | totals unchanged |
| ID allocator down | `docker compose stop postgres`; create > 1,000 links | generated creates eventually return 503; aliases and redirects keep working |
