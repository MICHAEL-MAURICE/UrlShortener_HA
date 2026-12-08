#!/usr/bin/env python3
"""spike_recovery.py RUN_DIR BASE PEAK SPIKE_SECONDS — derives spike impact and recovery time from timeline.csv.
Recovery = seconds after the spike ends until per-second p95 returns to ≤ 2× the pre-spike median p95 and in-flight
returns to ≤ 2× its pre-spike level, sustained for 5 s."""
import csv, statistics, sys
d, base, peak, spike = sys.argv[1], float(sys.argv[2]), float(sys.argv[3]), int(sys.argv[4])
rows = [r for r in csv.DictReader(open(f"{d}/timeline.csv"))]
warm = 5
t = lambda r: int(r["second"])
pre = [r for r in rows if warm + 5 <= t(r) < warm + 30]
during = [r for r in rows if warm + 30 <= t(r) < warm + 30 + spike]
after = [r for r in rows if t(r) >= warm + 30 + spike]
p95_pre = statistics.median(float(r["p95_ms"]) for r in pre)
infl_pre = statistics.median(float(r["max_inflight"]) for r in pre)
achieved = lambda rs: sum(int(r["reads"]) + int(r["writes"]) for r in rs) / max(1, len(rs))
rec = None
for i, r in enumerate(after):
    window = after[i:i + 5]
    if len(window) == 5 and all(float(x["p95_ms"]) <= max(2 * p95_pre, 5) and float(x["max_inflight"]) <= max(2 * infl_pre, 50) for x in window):
        rec = i; break
print(f"pre-spike: p95 median {p95_pre:.2f} ms, in-flight median {infl_pre:.0f}, throughput {achieved(pre):.0f}/s")
print(f"spike ({base:.0f}→{peak:.0f} rps for {spike}s): throughput {achieved(during):.0f}/s, p95 max {max(float(r['p95_ms']) for r in during):.1f} ms, "
      f"p99 max {max(float(r['p99_ms']) for r in during):.1f} ms, max in-flight {max(int(r['max_inflight']) for r in during)}, "
      f"errors {sum(int(r['errors']) for r in during)}, dropped {sum(int(r['dropped']) for r in during)}")
print(f"recovery after spike end: {'%d s' % rec if rec is not None else 'not recovered within window'}; "
      f"errors after spike {sum(int(r['errors']) for r in after)}")
