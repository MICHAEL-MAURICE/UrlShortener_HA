# Unplanned: host-level restart of the Docker daemon (2026-12-06 ~21:50 UTC)

Not a planned experiment. The session's worker process restarted, which killed dockerd and containerd and every
container without a clean shutdown, roughly 45 minutes after the last benchmark. Nothing was under load.

Observations after `dockerd` was started again:
- Containers came back through their restart policies.
- **PostgreSQL needed ~225 s of WAL redo** before accepting connections (postgres-recovery.log: "redo done …
  elapsed: 224.67 s"; ~3.2 GB of WAL since the last checkpoint). That is the cost of the phase-2 write tuning
  (`max_wal_size=4GB`, `checkpoint_timeout=15min`): fewer checkpoints during ingest, but longer crash recovery.
  With the PostgreSQL defaults (1 GB / 5 min), recovery would be bounded by much less WAL. The tuned values are
  local-compose settings. Aurora (the AWS design) does not replay WAL this way.
- Dependent services (api, worker) waited on the PostgreSQL health check, and redirects do not depend on
  PostgreSQL. A first `compose up` timed out while recovery was in progress; a second one succeeded.
- DynamoDB Local (`-sharedDb` on a volume), Redis and Redpanda data survived.
