# ADR-0007: Deployment target — AWS

**Status:** accepted

AWS provides a managed equivalent for each component the design needs:

| Need | AWS service |
|---|---|
| Key-value store with conditional writes + multi-region replication + streams | DynamoDB global tables |
| Edge cache with TTL ≤ origin s-maxage, viewer-response functions, per-request real-time logs | CloudFront + CloudFront Functions + real-time logs (Kinesis) |
| Edge L7 protection, bot control | AWS WAF, Shield (Standard; Advanced recommended at this volume) |
| Health-checked latency routing; external write-primary authority | Route 53 latency + failover records; Route 53 ARC |
| Regional cache | ElastiCache (Valkey, cluster mode, Multi-AZ) |
| Relational control plane + reporting, cross-region | Aurora PostgreSQL Global Database |
| Kafka-compatible stream | Amazon MSK (+ MSK Replicator) |
| Stateless containers with per-service autoscaling | ECS on Fargate (Graviton) |

Alternatives considered: Azure (Front Door + Cosmos DB + Event Hubs Kafka endpoint + Container Apps/KEDA) is a
close second. Front Door's per-request log delivery and 302 caching semantics would need the fallback mode in
ADR-0005.

Templates: `deploy/aws/terraform` (see [deployment.md](../deployment.md)).
