#!/usr/bin/env python3
"""chaos_compare.py ROOT [ROOT ...] — one row per chaos run under each ROOT (as written by a campaign that calls
chaos.sh once per run with OUT=ROOT/<exp>-f<fail>-r<rep>). Reports availability per phase, the 5xx burst in the
first 10 s after the recovery action, and click accounting (click-accounting.txt, counters summed over the redirect
replicas; exact producer-side figures) when present. Prints a markdown table and writes ROOT/compare.csv."""
import csv, glob, json, os, re, sys

def run_row(d):
    c = json.load(open(f"{d}/chaos.json"))
    pre, fail = c["pre_s"], c["fail_s"]
    rows = [r for r in csv.DictReader(open(f"{d}/timeline.csv")) if int(r["second"]) >= 5]
    def ph(lo, hi):
        rs = [r for r in rows if lo <= int(r["second"]) - 5 < hi]
        tot = sum(int(r["reads"]) + int(r["writes"]) for r in rs) or 1
        return rs, round(sum(int(r["ok"]) for r in rs) / tot, 5)
    _, a_before = ph(0, pre)
    dr, a_during = ph(pre, pre + fail)
    ar, a_after = ph(pre + fail, 10_000)
    burst = sum(int(r["status_5xx"]) for r in ar if int(r["second"]) - 5 < pre + fail + 10)
    last_err = max((int(r["second"]) - 5 - pre - fail for r in ar if int(r["errors"]) > 0), default=None)
    s = json.load(open(f"{d}/summary.json"))
    row = {"run": os.path.relpath(d), "experiment": c["experiment"], "fail_s": fail,
           "avail_before": a_before, "avail_during": a_during, "avail_after": a_after,
           "5xx_during": sum(int(r["status_5xx"]) for r in dr), "timeouts_during": sum(int(r["timeouts"]) for r in dr),
           "5xx_first10s_after_recover": burst, "last_error_second_after_recover": last_err,
           "404_valid": s.get("not_found_on_valid_codes", 0)}
    acc = f"{d}/click-accounting.txt"
    if os.path.exists(acc):
        kv = {}
        for line in open(acc):
            tag, rest = line.split(":", 1)
            for k, v in re.findall(r"(\w+)=(\d+)", rest):
                kv[f"{tag.strip()}_{k}"] = int(v)
        for k in ("published", "dropped_delivery_failed", "dropped_producer_queue_full", "dropped_buffer_full", "raw_click_inserts"):
            row[f"d_{k}"] = kv.get(f"after_{k}", 0) - kv.get(f"before_{k}", 0)
        row["redirects_302"] = s.get("status_codes", {}).get("302")
    return row

for root in sys.argv[1:]:
    rows = [run_row(os.path.dirname(p)) for p in sorted(glob.glob(f"{root}/*/*/chaos.json"))]
    if not rows:
        continue
    keys = list(dict.fromkeys(k for r in rows for k in r))
    with open(f"{root}/compare.csv", "w", newline="") as f:
        w = csv.DictWriter(f, keys); w.writeheader(); w.writerows(rows)
    print(f"## {root}\n\n| " + " | ".join(keys) + " |\n|" + "---|" * len(keys))
    for r in rows:
        print("| " + " | ".join(str(r.get(k, "")) for k in keys) + " |")
    print()
