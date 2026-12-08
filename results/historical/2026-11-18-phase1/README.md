# Historical results — phase 1 (2026-11-18/19)

Moved here unmodified from `results/` at the start of phase 2 (2026-12-06). These are the measurements cited as the
"historical baseline" in `docs/performance-report.md`. Integrity: `sha256sum -c SHA256SUMS`.

Caveats recorded at the time (see `docs/verification.md` of phase 1):
- one 4-vCPU VM; load generator, all services and infrastructure co-located, no CPU isolation;
- `load-edge.json` / `load-origin.json` were recorded with the worker image from *before* the consumer-lag fix;
- `backlog-gen.json` was a read-only run with the analytics worker stopped (isolated experiment);
- closed-loop load generator (64 VUs), latency measured from actual send time (not coordinated-omission corrected).
