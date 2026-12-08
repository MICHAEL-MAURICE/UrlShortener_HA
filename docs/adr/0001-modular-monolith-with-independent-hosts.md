# ADR-0001: Modular monolith with independently deployable hosts

**Status:** accepted

## Context
The redirect path runs at 100k rps with a p95 target under 100 ms. The control API is about 1% of that traffic,
and analytics is asynchronous. The three workloads have different scaling signals: request rate for redirects,
CPU for the API, consumer lag for analytics. They also have different failure tolerances: redirects must stay up
when analytics is down. The team is small, and the domain rules (code format, lifecycle, cache-entry semantics,
click schema) must be identical in every process.

## Options
1. **Microservices** (link service, redirect service, analytics service, separate repos and contracts). Independent
   scaling, but the shared rules get duplicated or shipped as a shared library anyway. It also adds network hops
   on the create path and contract versioning across teams that do not exist.
2. **Single deployable**. Simplest, but redirect capacity would scale with API and analytics load, and a worker
   memory leak or a slow SQL query would share fate with redirects.
3. **Modular monolith, separate hosts** *(chosen)*. One solution with `Domain` and `Application` shared by
   project reference, and three entry points (`Redirect.Host`, `Api.Host`, `Analytics.Worker`). Each is its own
   container image, ECS service, autoscaling policy and health check.

## Decision
Option 3. Each host composes only the infrastructure it needs (`AddRedirectPath`, `AddSql`, `AddAnalyticsProcessing`, …):
- The redirect host has **no** PostgreSQL dependency, so the SQL control plane can be down without affecting redirects.
- The API host has no Kafka consumer.
- The worker has no public endpoint.

## Consequences
- One version of the code-format, lifecycle and cache-entry rules. A change ships to all hosts in one PR.
- Deployments are per host, so a redirect-only change does not restart API tasks.
- Splitting into microservices later is mechanical: the ports are already the seams.
- Risk: a careless reference could pull SQL into the redirect host. The composition methods keep that visible in
  `Program.cs`, and the Clean Architecture project references prevent the inner layers from taking framework
  dependencies.
