# Deployment — AWS production topology

Target: AWS, two regions (`us-east-1` initial write primary, `us-west-2`), global edge. Templates:
`deploy/aws/terraform` (root + `modules/region`), `deploy/aws/edge/viewer-response.js`,
`deploy/aws/edge-log-bridge/`.

> **Verification status:** these templates have **not** been applied, and `terraform validate` was not run in the
> build environment (the Terraform provider registry was unreachable, and downloading the CLI was not permitted).
> Treat them as reviewed infrastructure code that needs `terraform init && terraform validate && terraform plan` in
> your account before first use. Known items to decide per account are listed in §4.

## Deployment modes at a glance

| Mode | How | Executed in this repository's verification? | Size / cost |
|---|---|---|---|
| **Local (laptop, ~2 vCPU / 4 GB)** | `docker compose -f docker-compose.yml -f deploy/compose/laptop.yml up -d --wait` (1 replica each, small heaps, no trace export), or `./scripts/bench/run.sh laptop` | Compose files and scripts yes; laptop profile limits are untested on a real laptop | free |
| **Single machine (4+ vCPU)** | `docker compose up -d --wait` (2 redirect replicas behind HAProxy); `--profile monitoring` adds Prometheus/Grafana; `REDIRECT_REPLICAS`/`API_REPLICAS`/`WORKER_REPLICAS` scale instances | ✅ every benchmark in `results/` | one VM |
| **Multi-machine (Docker)** | [§ Multi-machine](#multi-machine-docker) | ❌ only one machine was available | n hosts |
| **AWS, single region** | Terraform with `enable_secondary_region = false` ([§ AWS single region](#aws-single-region)) | ❌ not applied, not validated | ~$3.2k/month (S) — [capacity-and-cost §4.1](capacity-and-cost.md#41-representative-sizes-estimates) |
| **AWS, two regions** | Terraform defaults (§1–2 below) | ❌ not applied, not validated | ~$23k (M, 10k rps) to ~$150k (L, 100k rps) per month |

Sizing knobs in Terraform:
- `redirect_capacity`, `api_capacity` and `worker_capacity` (ECS min/max);
- `datastore_sizing` (ElastiCache node type and shard count, Aurora instance class, MSK broker type and volume);
- `edge_max_ttl_seconds`.

## 1. Resources created

### Global (us-east-1 provider)

| Resource | Purpose |
|---|---|
| `aws_cloudfront_distribution.edge` | Two origins: `origin.<domain>` (redirects, latency-routed, Origin Shield) and `write-origin.<domain>` (API, ARC-routed). Secret `X-Edge-Auth` custom header on both. Default behavior: custom cache policy (path-only key, min/default/max TTL 0/0/60), origin request policy (User-Agent, Referer, CloudFront-Viewer-Country), viewer-response function, real-time log config. `/api/*`: managed CachingDisabled + AllViewerExceptHostHeader. No error caching for 404/503. |
| `aws_cloudfront_cache_policy.redirects`, `aws_cloudfront_origin_request_policy.redirects` | As above |
| `aws_cloudfront_function.viewer_response` | 3xx → `Cache-Control: private, no-store` |
| `aws_cloudfront_realtime_log_config.clicks` + IAM role | 100 % sampling → Kinesis |
| `aws_wafv2_web_acl.edge` | IP reputation, common rule set, rate limits (all paths; shorten), Bot Control on `/api/*` |
| `aws_route53recoverycontrolconfig_cluster/control_panel/routing_control ×2/safety_rule` | Write-primary authority (ARC) |
| `aws_route53_health_check` (×2 recovery-control, ×2 HTTPS `/healthz/ready`) | Routing inputs |
| `aws_route53_record` origin (latency ×2), write-origin (failover ×2), apex A/AAAA → CloudFront | DNS |
| CloudWatch alarms: edge 5xx rate, DynamoDB replication latency | Paging |

### Shared data (primary-region provider)

| Resource | Purpose |
|---|---|
| `aws_dynamodb_table.mappings` | PK `short_code`, on-demand, Streams NEW_AND_OLD_IMAGES, PITR, SSE, deletion protection, replica in `us-west-2` |
| `aws_dynamodb_contributor_insights.mappings` | Hot-key detection |
| `aws_rds_global_cluster.control` | Aurora PostgreSQL 17 global database |
| `aws_kinesis_stream.edge_clicks` | Real-time log sink (on-demand; raise limits for viral headroom) |
| `aws_lambda_function.bridge` + event source mapping + SQS DLQ + IAM | Kinesis → MSK click events |
| `aws_secretsmanager_secret` edge-origin-secret, visitor-hash-key (replicated to us-west-2) | Secrets |

### Per region (`modules/region`, instantiated twice)

| Resource | Sizing (defaults) |
|---|---|
| VPC, 3 public + 3 private subnets, IGW, **3 NAT gateways**, DynamoDB gateway endpoint | 3 AZs |
| Security groups: ALB (CloudFront prefix list only) → app (8080) → data (6379/5432/9096) | |
| `aws_elasticache_replication_group` (Valkey 8, cluster mode, TLS, Multi-AZ) | 3 shards × (1 + 2 replicas), `cache.r7g.large`, `volatile-ttl` |
| `aws_rds_cluster` (+2 instances) joined to the global cluster | `db.r7g.2xlarge`, 14-day backups |
| `aws_msk_cluster` (Kafka 3.8, SASL/SCRAM + TLS) + SCRAM secret (KMS) + configuration | 3 × `kafka.m7g.large`, 1 TB each, RF 3, min ISR 2, 48 partitions, 7-day retention |
| `aws_ecs_cluster` (Container Insights enhanced) | |
| Task definitions `redirect` (2 vCPU / 4 GB), `api` (1/2), `worker` (1/2), Graviton, each with an ADOT collector sidecar | images from ECR, multi-arch |
| `aws_ecs_service` ×3 with deployment circuit breaker + rollback | redirect min 3 / max 60; api 2/20; worker 2/24 (primary), 1/24 (secondary: stream invalidator only) |
| Autoscaling: CPU 50 % (redirect, api), `ALBRequestCountPerTarget` 120k/min (redirect), consumer lag 50k (worker) | |
| `aws_lb` + HTTPS listener (TLS 1.3 policy), default 403; rules: `/healthz/ready`, `/api/*` with secret header, everything else with secret header | |
| CloudWatch alarms: redirect p99 > 100 ms, origin 5xx | |

Environment set per task (see `modules/region/ecs.tf`):
- `Region__Name`;
- `Region__LeaseProvider=Route53Arc` and the ARC routing-control ARN plus cluster endpoints;
- `IdAllocation__RegionSlot` (0 for us-east-1, 1 for us-west-2);
- DynamoDB table and region;
- Redis TLS endpoint;
- MSK SASL settings;
- `Edge__Mode=CloudFront` and the distribution id;
- `Network__TrustedProxies` = VPC CIDR;
- OTLP → sidecar.

Secrets via ECS `secrets`: edge secret, visitor-hash key, MSK credentials, PostgreSQL connection string.

## 2. Deploying

Prerequisites:
- ACM certificates for the domain (us-east-1) and the regional origins.
- A Route 53 hosted zone.
- ECR repositories.
- A Terraform state bucket.

1. **Build and push multi-arch images** (the Dockerfile picks the RID from `TARGETARCH`):
   ```bash
   for app in Redirect.Host Api.Host Analytics.Worker Init; do docker buildx build --platform linux/arm64,linux/amd64 --build-arg APP=UrlShortener.$app -t <ecr>/urlshortener/$(echo $app | cut -d. -f1 | tr A-Z a-z):<ver> --push .; done
   ```
2. **Build the bridge package**:
   ```bash
   (cd deploy/aws/edge-log-bridge && pip install -r requirements.txt -t build && cp handler.py build/)
   ```
3. **Apply**: `cd deploy/aws/terraform && cp terraform.tfvars.example terraform.tfvars` (edit), then
   `terraform init && terraform plan && terraform apply`.
4. **Secrets**:
   - Set `visitor-hash-key` (random 32+ bytes).
   - Set the MSK SCRAM secret (`{"username","password"}`).
   - Set the PostgreSQL connection string per region, using an app-scoped user rather than the master.
5. **Initialize** (once, primary region): run the `init` image as a one-off ECS task with the primary region's
   environment. It is idempotent and does the following:
   - runs the SQL migrations;
   - seeds plans, allocator slots and blocklist (with `Init__SeedDemoUsers=false`);
   - creates the `click-events` topic.

   Create the lease item with `Region__Name=us-east-1` (the table itself is created by Terraform). Then **turn the
   us-east-1 ARC routing control ON**.
6. **MSK Replicator**: configure us-west-2 → us-east-1 replication of `click-events`. The worker's
   `SubscribePattern` already matches the prefixed replica topic. Not included in Terraform; it is configured per
   account pairing.
7. **Smoke** against `https://<domain>`: `EDGE=https://<domain> API=https://<domain> ./scripts/smoke.sh`. Sections 1,
   5, 7 and 9 use local `docker compose` commands, and sections 3–4 also query the origin directly, so those parts
   need adapting. The `X-Cache` checks work unchanged, because CloudFront reports `Hit from cloudfront`.

## Multi-machine (Docker)

> **Not executed** — only one machine was available. Written for operators who have several Linux hosts on one
> private network.

The compose services can be split across hosts:

```text
host A (data)      redis, postgres, dynamodb (or real DynamoDB), redpanda      ← 4+ vCPU, fast disk
host B..N (app)    redirect ×k, api ×k, worker ×k                              ← 2–8 vCPU each
host LB            HAProxy (deploy/compose/haproxy/haproxy.cfg with static server lines for B..N), edge emulator
hosts G1..Gm       load generators (scripts/bench/distributed.sh, SSH mode)
```

1. On every host, use the same `docker-compose.yml` but start only that host's services, for example
   `docker compose up -d redis postgres dynamodb redpanda init`. Publish the data ports on the **private**
   interface only (bind addresses such as `10.0.0.10:6379:6379`), never on a public one.
2. On the app hosts, override the connection settings to point at host A: `Redis__ConnectionString`,
   `Postgres__ConnectionString`, `DynamoDb__ServiceUrl`, `Kafka__BootstrapServers` (advertise Redpanda with host A's
   private address).
3. In HAProxy, replace `server-template … redirect:8080` with one `server rN 10.0.1.N:8080 check` line per app host.
   Add the LB's address to `Network__TrustedProxies__*` on the app hosts.
4. Run the generators from separate hosts. Check each generator's `generator_cpu_percent` and `late_dispatch_max_ms`
   in its `summary.json`; merging is automatic.

What this would show that the single-VM runs cannot: real scaling of the redirect tier (each host brings its own
CPU, memory bandwidth, NIC and kernel), the network cost per request, and the first shared bottleneck in the
datastores rather than in the CPU every component shares.

## AWS single region

> **Not applied and not validated** (see the status note above).

`terraform.tfvars`: set `enable_secondary_region = false`. This deploys one regional stack (VPC, ALB, ECS services
with autoscaling, ElastiCache, Aurora, MSK), the DynamoDB table without a replica, CloudFront + WAF, and ARC with a
single routing control. Region loss then means restore (PITR and backups, RTO hours), not promotion.

## 3. Coverage: what was exercised locally vs what needs AWS

| Behavior | Local (docker compose) | Needs the target environment |
|---|---|---|
| 302 + independent browser/edge cache policies, edge hit/miss, `s-maxage` ≤ lifetime | ✅ edge emulator (smoke §3–4) | CloudFront cache-policy and function behavior (incl. 302 caching with `s-maxage`) |
| Edge invalidation on disable, purge-failure bound | ✅ emulator purge API (§5); retry/bound logic unit-tested by design | CloudFront `CreateInvalidation` latency at scale |
| Edge click capture, count-once rule | ✅ emulator writes the same events (§6) | Real-time logs → Kinesis → Lambda bridge; bridge mapping tested with `test_handler.py` only |
| Redis cache-aside, fencing, coalescing, hot keys, negative caching | ✅ unit + integration + load | ElastiCache cluster-mode failover timing |
| Redis outage degradation | ✅ container stop (smoke §9), bad endpoint (integration) | |
| DynamoDB conditional writes, concurrent aliases, lifecycle | ✅ DynamoDB Local | Global-table replication lag, PITR restore |
| Cross-region invalidation via Streams | ✅ single-region stream (integration test) | Replicated stream records in a second region |
| Write lease, fail-closed, epoch gap | ✅ emulated lease item (`init move-lease`, drill run) | ARC routing controls, Route 53 failover records, Aurora global failover |
| Analytics pipeline, replay idempotency, freshness | ✅ Redpanda + PostgreSQL (smoke §6–7, integration) | MSK SASL/TLS, MSK Replicator, Aurora sharding (not implemented) |
| Distributed quotas, trusted proxies | ✅ | ALB + CloudFront forwarded-IP chain |
| WAF / Shield / Bot Control | ❌ | ✅ |
| Autoscaling policies | ❌ (fixed replicas) | ✅ |
| Global latency / availability SLOs | ❌ (single VM) | ✅ (CloudFront logs, Synthetics) |

## 4. Account-specific decisions before first apply
- Aurora engine version availability in both regions (`17.4` is pinned in the templates).
- Kinesis on-demand limits, or provisioned shards, for viral headroom.
- Shield Advanced subscription. It is an account-level purchase and is not in Terraform.
- Whether PITR is needed on both DynamoDB replicas (cost; see capacity §4).
- ADOT collector configuration. The templates use the image's built-in `ecs-cloudwatch-xray.yaml`; add a custom
  config to export the `UrlShortener` namespace metric used by the worker autoscaling policy.
- The ALB secret-header rule reads the secret at plan time, so the value lands in Terraform state: protect the state
  bucket, or rotate via a Lambda-backed rule.
