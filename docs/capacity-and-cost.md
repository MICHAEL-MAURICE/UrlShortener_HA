# Workload, sizing and cost

Everything here is a **design estimate** unless it is labelled *measured*. Measured numbers come from one 4-vCPU,
16 GB VM running the whole stack and the load generator together ([verification.md](verification.md)). They prove
the mechanisms work; they do not prove global capacity. All prices are 2026 us-east-1 on-demand list prices as
recalled at design time; re-price with the AWS Pricing Calculator before committing.

## 1. Workload assumptions

| Parameter | Value | Note |
|---|---|---|
| Global redirect rate, design peak | **100,000 rps** | busy hour, all regions |
| Peak : average | 2.5 : 1 | diurnal; average 40,000 rps |
| Redirect : create | **100 : 1** | 1,000 creates/s at peak, 400/s average |
| Redirects per month | 104 × 10⁹ | 40k × 2.59M s |
| Creates per year | 12.6 × 10⁹ | 5-year total 63 × 10⁹ mappings |
| Mapping item size | ~400 B | URL ~150 B + attributes + overhead |
| Traffic mix (latency SLO) | 100:1 reads:writes; Zipf(s = 1.0) key popularity; ~2 % 404s; ≥ 50 % edge hits | as used by `tools/UrlShortener.LoadTest` |
| Viral spike | **one link at +200,000 rps** for 10 min on top of the baseline | sized separately below |
| Regions | 2 (us-east-1 primary write, us-west-2) | both serve reads; either must carry 100 % after a region loss |

## 2. Baseline sizing (peak 100k rps)

### 2.1 Edge hit rate
- Links with ≥ ~1 request per minute per edge location hit at nearly 100 %. With Origin Shield, the origin sees about
  one request per key per 60 s.
- Long-tail links clicked less than once per minute per location always miss.
- Assumption: **50 % edge hit ratio at peak**, which gives **50k rps to the origins**. This is conservative: social
  traffic is heavily skewed, and the measured local hit ratio with a Zipf(1.0) mix over 2,000 links was 99 %, but
  that key set is tiny.

### 2.2 Regional cache hit rate

| Layer | Assumption | Resulting load (peak) |
|---|---|---|
| L1 | 30 % of origin requests | Redis GETs: 50k × 0.7 = **35k ops/s** across both regions |
| Redis | 80 % hit (15-min TTL; social clicks cluster in time) | DynamoDB: 35k × 0.2 = **7k reads/s** (2.8k/s average) |

Measured locally, origin-only:
- L1 served 87–90 % of the mixed run and 96 % of the viral run.
- Redis served most of the rest.
- DynamoDB was reached about once per new link (1,984 store reads for 2,000 links, cold), and fewer than 200 times
  when warm.

Redis memory:
- 100k rps × 3600 s × ~20 % distinct = 72M distinct links per peak hour.
- The 15-minute working set is about 18M entries × ~350 B ≈ **6.3 GB**, plus negative entries, limiter keys and
  tombstones.
- Provisioned: 3 shards × `cache.r7g.large` (13 GiB each), 2 replicas per shard, so about 4× headroom.
- 35k ops/s is far below what 3 shards can do. A single hot key lands on one shard, but L1 absorbs it.

### 2.3 Origin throughput (redirect hosts)
- Planning figure: **2,000 rps per 2-vCPU Graviton task at ≤ 50 % CPU**. Deliberately conservative.
- Measured: one redirect replica sustained 9.9–12.8k rps (p95 12–17 ms client-side) while sharing 4 vCPUs with the
  load generator, Redis, DynamoDB Local, Postgres, Kafka and the edge emulator.
- At 50k rps origin load that is **25 tasks globally**. Each region must be able to absorb the full 50k after a region
  loss, so `max_capacity` is 60 per region.
- Target tracking on `ALBRequestCountPerTarget` (120k/min) and CPU (50 %). The minimum of 3 per region spreads over
  AZs.
- Scale-out takes 60–90 s, so the 50 % CPU target is the buffer for a 2× step.

### 2.4 Datastore load (DynamoDB)

| | Peak | Average | Unit cost |
|---|---|---|---|
| Reads (eventually consistent, ≤ 4 KB) | 7k/s | 2.8k/s | 0.5 RRU each |
| Strongly consistent re-reads | only on misses (~2 % of traffic) | | 1 RRU |
| Writes | 1,000 creates/s | 400/s | 1 WRU each (item ≤ 1 KB), replicated → 1 rWRU in the second region |
| Lifecycle updates | negligible | | |

Partitioning: random 7-char keys spread uniformly. The only hot-partition risk is a viral key; it is absorbed above
the table and flagged by Contributor Insights.

### 2.5 Storage growth

| Store | Year 1 | Year 5 | Note |
|---|---|---|---|
| DynamoDB mappings (per replica) | 12.6 × 10⁹ items ≈ **5.0 TB** | 63 × 10⁹ ≈ **25 TB** | Archival drops `long_url` from old inactive items. Standard-IA table class cuts storage cost 60 % (reads are mostly cached). |
| Raw clicks, 30 days | 104 × 10⁹ rows × ~120 B ≈ **12.4 TB** steady state | same | partitioned by day; purged by `DROP PARTITION` |
| Aggregates | ~(active links × days) rows | grows slowly | kept for history |
| HLL sketches | 4 KB per link-day with clicks | | candidate for a sparse encoding or p = 11 |
| Kafka | 7-day retention × ~25 MB/s average ≈ 15 TB per region with RF 3 | | |

ID space: 5 years uses 14.3 % of one region slot; the slot lasts about 35 years at the average rate
([ADR-0003](adr/0003-id-generation-range-allocation.md)).

### 2.6 Analytics throughput <a id="analytics"></a>

At peak, 100k click events/s arrive (every redirect is a click, at the edge or the origin):

| Stage | Capacity plan | Measured locally |
|---|---|---|
| Capture (redirect host) | Non-blocking `TryWrite`, 50k-event buffer per task | 0 dropped events in all runs |
| Edge logs | Kinesis on-demand. 100k records/s needs ≥ 100 shards' worth (1,000 records/s/shard). **Raise the account's on-demand limits or provision 300 shards for viral headroom.** | n/a (emulator writes Kafka directly) |
| Kafka / MSK | 48 partitions, key = short code (`Kafka:KeySpread=1`, phase 2), ~30 MB/s per region | Redpanda single node, 12 partitions |
| Worker | ~15k events/s per worker against an unshared PostgreSQL writer, so ~7–10 workers at peak, spread over reporting shards | **Phase 2, isolated drain, 300k events / 20k links, worker + PostgreSQL sharing 4 vCPUs: 1 worker 16.3k events/s, 2 → 17.8k, 4 → 19.3k, 8 → 15.5k (PostgreSQL saturated).** Exact counts in every run. Before phase 2: 6.2k/s for one worker, and no gain from more workers (`event_id` keys made every worker contend for every link's rows). |
| Reporting store | `raw_clicks` insert is the dominant cost. Assume ≤ 25k events/s per Aurora writer, so **4 shards by `hash(short_code)`** at peak. **Sharding is not implemented in this repo**: `IClickSink`/`IStatsReader` would route by shard. Above ~150k/s, move raw + dedupe to ClickHouse (ADR-0006). | single PostgreSQL |

**This is the main scaling bottleneck of the implemented system.** Locally, analytics freshness degraded to 84 s
while a 15k rps load ran on the same 4 vCPUs (phase 1). Redirects stayed correct, which is the intended degradation
order. Phase 2 measurements and changes are in [performance-report.md §8](performance-report.md).

**Partition-key trade-off (phase 2).**
- Keying by short code lets each worker own a disjoint set of aggregate rows: no cross-worker row-lock contention,
  and a batch collapses all of one link's events into one upsert.
- The cost: one viral link's events all land on **one partition**, so one worker. `Kafka:KeySpread=N` spreads each
  code over N sub-keys (`code#hash % N`). It measured 26–31 % slower at 1–8 workers with N = 4 (more rows per batch),
  but it bounds a single link's share of a partition.
- Recommendation: keep N = 1 by default. Raise it (4–8) if per-partition lag alarms fire during viral events. It is
  a configuration change, and consumers do not depend on ordering.

## 3. Viral spike sizing (+200k rps on one link)

| Layer | Effect | Mitigation |
|---|---|---|
| Edge | ~100 % hits; origin sees ~1 request per 60 s per Origin Shield for that key | `s-maxage` 60 s, Origin Shield, request collapsing |
| Origin / L1 / Redis / DynamoDB | ~0 extra load (the cold start is collapsed by single-flight) | coalescing; measured viral cold run: 1 store read for the hot key |
| Edge logs (Kinesis) | +200k records/s, so 300k/s in total | on-demand limits raised, or provisioned shards (see above); Lambda parallelization factor 4 |
| Kafka | +200k events/s for **one** link. With key = short code (phase-2 default) they land on one partition, so one worker. | Set `Kafka:KeySpread` to 4–8 for viral headroom (§2.6). Freshness degrades for that link first; redirects are unaffected. |
| Workers | lag grows: 200k/s for 10 min ≈ 120M extra events. At ~100k/s spare capacity (10 workers) that drains in about 20 min | Autoscaling on consumer lag (target 50k per worker, max 24). Freshness degrades; redirects do not. |
| Aggregate rows for the viral code | each batch upserts the same `click_hourly` and HLL rows | batching (≤ 1 upsert per row per batch per worker) and sorted lock order; ~100 upserts/s per row is fine |
| Redirect hosts' click buffers | only for direct traffic | drop + count, reduced detail above 80 % fill |

## 4. Cost (monthly, order of magnitude) <a id="cost"></a>

| Item | Basis | List $/month |
|---|---|---|
| **CloudFront requests** | 104 × 10⁹ HTTPS requests × $0.01/10k | **~104,000** |
| CloudFront Functions | 104 × 10⁹ × $0.10/M | ~10,400 |
| CloudFront real-time logs | $0.01 per M lines | ~1,000 |
| Edge data transfer | ~47 TB (302s ≈ 450 B) | ~3,500 |
| AWS WAF requests | 104 × 10⁹ × $0.60/M, **or** Shield Advanced ($3,000/month), which covers WAF request fees for protected resources | 62,000 → **3,000** |
| Kinesis (edge logs) + Lambda bridge | on-demand, ~31 TB/month in | ~4,000 |
| DynamoDB reads / writes | 3.6 × 10⁹ RRU; 2.1 × 10⁹ WRU (2 regions) | ~450 / ~1,300 |
| DynamoDB storage + PITR | year 1: 5 TB × 2 replicas standard (IA: ~1,000); PITR on primary +1,000 | ~2,500–3,500 (year 5: 6–13k) |
| ECS Fargate (Graviton) | ~40 redirect + 6 API + 8 worker tasks avg | ~2,500 |
| ElastiCache | 9 × r7g.large per region × 2 | ~2,300 |
| Aurora | control plane 2 × r7g.2xlarge × 2 regions + 4 analytics shards × 2 | ~10,000 + I/O + storage |
| MSK | 3 × m7g.large × 2 regions + storage | ~1,500 |
| NAT, ALB, Route 53, ARC (cluster ~$2/h), CloudWatch | | ~4,000 |
| **Total** | | **~$150k/month at list**, ≈ **$1.45 per million redirects** |

Edge request pricing is about 75 % of the bill. At 100 billion requests/month, negotiated CloudFront pricing (or a
security savings bundle) and Shield Advanced change the total far more than any origin-side optimization. Serving
without an edge cache would cut the request fee, but it gives up DDoS absorption, global latency, and viral-spike
protection (ADR-0005). Origin compute and storage are small by comparison.

### 4.1 Representative sizes (estimates)

**Estimates, not quotes.** These are 2026 us-east-1 on-demand list prices as recalled at design time, with
Graviton/arm64 everywhere. Re-price with the AWS Pricing Calculator. Nothing here was deployed or billed. The
Terraform templates expose `redirect/api/worker_capacity` and `datastore_sizing`, which set the per-size values below.

| | **S — starter** | **M — growth** | **L — design target** |
|---|---|---|---|
| Traffic | 1 region; ≤ 1M redirects/day (~30M/month, peak ~100 rps) | 2 regions; peak 10k rps (≈ 10.4 × 10⁹ redirects/month) | 2 regions; peak 100k rps (≈ 104 × 10⁹/month), §1 |
| `enable_secondary_region` | false | true | true |
| ECS tasks (min) redirect / api / worker | 3 / 2 / 2 | 4 / 2 / 2 per region | 3–60 / 2–20 / 2–24 per region (autoscaled) |
| `datastore_sizing` | cache.t4g.medium × 1 shard × (1 + 1); Aurora db.r7g.large; kafka.t3.small, 100 GB | cache.r7g.large × 1 shard × (1 + 2); db.r7g.large; kafka.m7g.large, 500 GB | defaults (§2) |
| CloudFront requests + functions + logs | ~$35 | ~$11.5k | ~$115k |
| WAF / Shield | ~$45 (WAF) | ~$3k (Shield Advanced) | ~$3k (Shield Advanced) |
| Fargate | ~$290 | ~$1k | ~$2.5k |
| ElastiCache | ~$95 | ~$1k | ~$2.3k |
| Aurora (instances + I/O + storage) | ~$430 | ~$1k | ~$10k+ |
| MSK | ~$130 | ~$1.2k | ~$1.5k |
| DynamoDB, Kinesis, Lambda | ~$45 | ~$1k | ~$8k |
| NAT, ALB, Route 53, CloudWatch | ~$290 | ~$1k | ~$4k |
| Route 53 ARC cluster (~$2.50/h) | ~$1.8k | ~$1.8k | ~$1.8k |
| **Total / month** | **~$3.2k** (~$1.4k without ARC) | **~$23k** | **~$150k** (§4) |
| $ per million redirects | ~$100 (fixed costs dominate) | ~$2.2 | ~$1.45 |

Notes:
- **ARC dominates the small size.** The templates always create the ARC cluster, which is the write-primary
  authority. A single-region deployment could use the DynamoDB lease provider instead; that provider is exercised
  locally by `init move-lease`. Making ARC optional in Terraform is not implemented.
- `cache_replicas` must be ≥ 1 while Multi-AZ automatic failover is enabled.
- For M and L, the CloudFront request fee is 50–75 % of the bill. Negotiated pricing matters more than any origin-side
  optimization.

## 5. Bottlenecks, in order

1. **Analytics reporting store write rate.** Single-writer PostgreSQL. Measured locally on shared cores: 16k events/s
   with one worker, saturating at ~19k events/s with 4 workers.
   Needs sharding by short code (not implemented) or ClickHouse at the 100k/s design peak.
2. **Edge-log ingestion during viral spikes.** Kinesis shard and limit headroom must be pre-provisioned; the bridge
   Lambda must be able to scale.
3. **Edge request cost.** See §4.
4. **DynamoDB storage growth and PITR cost** over 5 years. Mitigated by archival, table class choice, and PITR on
   one replica plus scheduled exports.
5. **Region-loss headroom.** Each region must scale to the full origin load. Autoscaling covers it in about 2 minutes;
   until then, the 50 % CPU target and the edge (cached keys keep serving) are the buffer.
6. Non-bottlenecks by design:
   - the ID allocator (one SQL round trip per 1,000 creates per process);
   - the create path (~1k/s on a conditional `PutItem`);
   - a hot key in Redis (L1 + edge);
   - a hot Kafka partition: **no longer true by default** since keys are short codes; see §2.6 and `KeySpread`.
