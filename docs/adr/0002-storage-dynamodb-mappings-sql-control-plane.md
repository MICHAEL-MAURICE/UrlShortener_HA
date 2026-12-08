# ADR-0002: DynamoDB for mappings; Aurora PostgreSQL for control plane and reporting

**Status:** accepted

## Context
- Mappings: billions of items, a single access pattern (get by `short_code`), conditional insert for uniqueness,
  multi-region reads, and no joins.
- Users, plans, quotas and ownership are relational and small.
- Click reporting needs aggregation over time ranges.

## Decision
- **Mappings → DynamoDB**, one table, partition key `short_code` (S), on-demand capacity, global table across two
  regions, PITR, Streams (NEW_AND_OLD_IMAGES).
  - Uniqueness for generated codes *and* aliases is a single primitive: `PutItem` with `attribute_not_exists(short_code)`.
  - The item contains no counters, so redirects never write to it and the hot read item never takes write traffic.
  - Short codes hash uniformly across partitions. One hot key is absorbed by the edge, L1 and Redis before it
    reaches the table. Contributor Insights flags any key that does get through.
- **Control plane → Aurora PostgreSQL** (global database): `users`, `plans`, per-user quota overrides, the `links`
  ownership index, `id_allocator`, `blocked_domains`, `abuse_reports`, `link_archive`.
- **Reporting → the same engine, separate tables**: `raw_clicks` (dedupe key, 30-day retention), `click_hourly`,
  `click_daily_dim`, `click_daily_unique` (HyperLogLog). At the 100k events/s design peak this is sharded by
  `short_code` across several Aurora clusters, or moved to an analytical store
  ([capacity](../capacity-and-cost.md#analytics)). Locally it is one PostgreSQL instance.

## Alternatives
- **Cassandra / ScyllaDB**: LWT gives conditional inserts, but it carries the operational burden of running a
  database; DynamoDB is managed.
- **Mappings in PostgreSQL**: workable to a few billion rows with partitioning, but multi-region reads need Aurora
  Global replicas plus sharding at 50k rps origin load.
- **Cosmos DB**: equivalent capability on Azure. Rejected only because the target cloud is AWS (ADR-0007).

## Consequences
- The mapping item is authoritative for ownership (`user_id`). The SQL `links` index is written best-effort after the
  conditional insert. A failed index write is counted in `urlshortener.links.index_failures` and repaired by the
  reconciliation job described in the runbook; it never affects redirects or authorization.
- Two stores means there is no cross-store transaction. The create path orders writes so that the authoritative one
  (DynamoDB) happens first.
