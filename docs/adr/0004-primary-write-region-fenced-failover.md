# ADR-0004: Primary write region with a fail-closed lease (Route 53 ARC)

**Status:** accepted

## Context
Reads are served in every region. Writes are uniqueness reservations (aliases) and lifecycle changes. DynamoDB
global tables (multi-region eventual consistency) resolve concurrent writes with last-writer-wins, which would
silently give one alias to two users.

## Options
1. **Multi-region active-active writes**: LWW breaks alias uniqueness. Rejected.
2. **Globally consistent reservation store**, e.g. DynamoDB multi-region strong consistency (MRSC) or Spanner-like
   stores. Gives RPO 0 and no failover procedure, at the cost of cross-region write latency on every create and
   fixed region sets. A valid alternative if ~0 RPO for aliases becomes a requirement. The code is unchanged except
   for removing the lease.
3. **Single primary write region with fenced failover** *(chosen)*.

## Decision
- **Authority**: a Route 53 Application Recovery Controller routing control per region (ON = write primary). The ARC
  data plane is a 5-region cluster, so the answer does not depend on either application region being healthy.
  Implemented by `ArcWriteLease` (`Region:LeaseProvider=Route53Arc`). Locally `DynamoWriteLease` emulates it with a
  `~write-lease` item.
- **Fail closed**: the lease answer is cached for `LeaseCacheTtl` (2 s). If it cannot be re-confirmed within
  `LeaseMaxStaleness` (5 s), the region stops writing (`503 not_write_region` / `store_unavailable`).
- **Promotion delay**: the runbook turns the new region's control ON at least `PromotionDelay` (10 s) after turning
  the old one OFF. The emulation enforces this from the lease's `since` timestamp. Since 10 s > 5 s, the old and new
  primaries never write concurrently, assuming clocks within ±1 s (Amazon Time Sync).
- **Epoch**: incremented on each failover. The ID allocator applies its one-time gap on a new epoch (ADR-0003).
- **Routing**: `write-origin.<domain>` uses Route 53 failover records bound to ARC recovery-control health checks,
  so CloudFront's `/api/*` behavior follows the lease.

## Concurrent writes during a region failure
- Generated codes cannot collide: they come from disjoint region slots.
- An alias written in the old primary in the last ~1 s before an unclean failure may not have replicated. The new
  primary could accept the same alias, and LWW would pick one when the old region returns. This is the only
  non-zero-RPO uniqueness case. It is bounded by replication lag (alarm at p99 > 5 s) and detected by the
  post-failover reconciliation step in the runbook (compare stream records for keys with two `created_region`
  values).

## Read-after-create and replication lag
- In the write region: creation writes Redis directly (version 1) and the store read uses a consistent re-read
  before declaring a miss. A new link is therefore readable immediately.
- In other regions: the link appears after DynamoDB replication (typically < 1 s). The local stream invalidator then
  overwrites any cached negative entry. Generated codes are unknown to anyone until the 201 response, so in practice
  this only affects aliases that someone requested before they were created.
