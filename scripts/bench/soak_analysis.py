#!/usr/bin/env python3
"""soak_analysis.py RUN_DIR — per-minute latency and resource trends for a soak run (timeline.csv + resources.csv).
Flags: latency drift (last-minute p95 vs first-minute p95), memory growth (linear slope of working set per service),
Kafka lag growth, thread-pool queue growth."""
import collections, csv, sys
d = sys.argv[1]
tl = [r for r in csv.DictReader(open(f"{d}/timeline.csv"))]
mins = collections.defaultdict(list)
for r in tl:
    mins[int(r["second"]) // 60].append(r)
print("minute,throughput_rps,p95_ms_median,p99_ms_max,errors,max_inflight")
p95s = []
for m in sorted(mins):
    rs = mins[m]
    thr = sum(int(r["reads"]) + int(r["writes"]) for r in rs) / len(rs)
    p95 = sorted(float(r["p95_ms"]) for r in rs)[len(rs) // 2]
    p95s.append(p95)
    print(f"{m},{thr:.0f},{p95:.2f},{max(float(r['p99_ms']) for r in rs):.1f},{sum(int(r['errors']) for r in rs)},{max(int(r['max_inflight']) for r in rs)}")
series = collections.defaultdict(list)
try:
    for r in csv.DictReader(open(f"{d}/resources.csv")):
        series[(r["metric"], r["label"])].append((int(r["unix_time"]), float(r["value"])))
except FileNotFoundError:
    pass
def slope(pts):
    if len(pts) < 3: return 0.0
    n = len(pts); mx = sum(p[0] for p in pts) / n; my = sum(p[1] for p in pts) / n
    den = sum((p[0] - mx) ** 2 for p in pts)
    return sum((p[0] - mx) * (p[1] - my) for p in pts) / den if den else 0.0
print("\ntrend,label,first,last,slope_per_hour")
for (metric, label), pts in sorted(series.items()):
    if metric in ("memory_bytes_by_service", "kafka_consumer_lag", "threadpool_queue_by_job", "threadpool_threads_by_job", "redis_memory_bytes", "pg_connections"):
        pts.sort()
        print(f"{metric},{label},{pts[0][1]:.0f},{pts[-1][1]:.0f},{slope(pts) * 3600:.0f}")
if p95s:
    print(f"\nlatency drift: first-minute p95 {p95s[0]:.2f} ms → last-minute p95 {p95s[-1]:.2f} ms")
