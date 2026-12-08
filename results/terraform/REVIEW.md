# Terraform review — phase 2 (2026-12-06)

## What could and could not be executed
| Step | Status |
|---|---|
| `terraform fmt -check` | **Not run.** Downloading the Terraform CLI was refused by this environment's tool policy, and the session did not work around that. |
| `terraform init` / `validate` / `plan` | **Not run** (no CLI; no provider registry access; no AWS account or authorization for paid resources). |
| HCL parser check (python-hcl2) | **Not run.** It was also refused by the environment's tool policy. |
| Manual review | Done: every `.tf` file was read; brace balance was checked on the edited files; every reference added in phase 2 was traced (below). |
| `apply` | Not attempted. No billable resources were created. |

## Changes made in phase 2 (manual review only)
1. `enable_secondary_region` (bool, default true):
   - `module.secondary` has `count`;
   - regional resources (Route 53 latency and failover records, health checks, ARC routing controls, alarms) are
     derived from `local.regions`, built with `try(module.secondary[0], null)`;
   - replica blocks for DynamoDB and Secrets Manager are `dynamic`;
   - the `regional_albs` output is a map.
2. `datastore_sizing` object variable:
   - defaults equal the previously hard-coded values (cache.r7g.large × 3 shards × 2 replicas, db.r7g.2xlarge,
     kafka.m7g.large with 1,000 GB);
   - it is passed to both region modules, so the S/M sizes in docs/capacity-and-cost.md §4.1 can be expressed
     without editing the module.
3. ECS worker environment:
   - `Kafka__KeySpread=1`, `Kafka__BatchSize=5000`, `Kafka__BatchWindowMs=1000` (phase-2 measured settings);
   - a comment explains why worker count beyond the reporting-store shard count does not add throughput.

## Findings to resolve in a real account (not fixable without `plan`)
- Provider-schema errors (attribute names, required arguments) can only be caught by `terraform validate`. Treat the
  first `plan` as the real review.
- The ARC cluster (~$2.50/h) is always created, even for a single region. Making it optional needs a lease-provider
  switch in the ECS environment (the DynamoDB lease provider exists in code).
- The ALB secret-header rule reads the edge secret at plan time, so the value lands in state. Protect the state
  bucket (already noted in docs/deployment.md §4).
- `cache_replicas = 0` is incompatible with Multi-AZ automatic failover. There is no validation block for it.
