#!/usr/bin/env python3
"""chaos_analysis.py RUN_DIR PRE FAIL_S — availability and recovery per phase from timeline.csv (warm-up = 5 s)."""
import csv, sys
d, pre, fail = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
rows = [r for r in csv.DictReader(open(f"{d}/timeline.csv")) if int(r["second"]) >= 5]
def phase(lo, hi):
    rs = [r for r in rows if lo <= int(r["second"]) - 5 < hi]
    tot = sum(int(r["reads"]) + int(r["writes"]) for r in rs) or 1
    ok = sum(int(r["ok"]) for r in rs)
    return {"seconds": len(rs), "requests": tot, "availability": round(ok / tot, 5), "404": sum(int(r["not_found"]) for r in rs),
            "5xx": sum(int(r["status_5xx"]) for r in rs), "timeouts": sum(int(r["timeouts"]) for r in rs),
            "p99_max_ms": max((float(r["p99_ms"]) for r in rs), default=0)}
before, during, after = phase(0, pre), phase(pre, pre + fail), phase(pre + fail, 10_000)
rec = None
for r in rows:
    s = int(r["second"]) - 5
    if s >= pre + fail and int(r["errors"]) == 0 and int(r["not_found"]) == 0:
        rec = s - (pre + fail); break
print(f"before: {before}\nduring: {during}\nafter:  {after}\nfirst error-free second after recovery action: {rec}")
