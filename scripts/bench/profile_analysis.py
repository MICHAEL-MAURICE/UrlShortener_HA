#!/usr/bin/env python3
"""Summarise a dotnet-trace speedscope export: time spent waiting in Monitor.Enter_Slowpath (lock contention),
attributed to the nearest application/library frames, plus the share of exception-handling frames.
Usage: profile_analysis.py redirect.speedscope.json OUT_DIR  → OUT_DIR/locks.txt"""
import collections, json, os, sys

d = json.load(open(sys.argv[1]))
frames = [fr["name"] for fr in d["shared"]["frames"]]
target = {i for i, n in enumerate(frames) if n.endswith("Monitor.Enter_Slowpath(class System.Object)")}
keys = ("UrlShortener", "Channel", "StackExchange", "Npgsql", "Amazon", "Kafka", "Caching", "Http", "OpenTelemetry",
        "Metrics", "Kestrel", "Logging", "Polly")
agg = collections.Counter(); total = 0.0; span_total = 0.0
for p in d["profiles"]:
    if p.get("type") != "evented":
        continue
    span_total += p["endValue"] - p["startValue"]
    stack = []; opened = {}
    for e in p["events"]:
        if e["type"] == "O":
            stack.append(e["frame"])
            if e["frame"] in target:
                opened[len(stack)] = (e["at"], [frames[f] for f in stack])
        else:
            if e["frame"] in target and len(stack) in opened:
                at, st = opened.pop(len(stack)); dur = e["at"] - at
                total += dur
                app = [n.split("!")[-1] for n in st if any(k in n for k in keys)]
                agg[" ← ".join(app[::-1][:3]) or "(runtime frames only)"] += dur
            if stack:
                stack.pop()
lines = [f"time inside Monitor.Enter_Slowpath across all threads: {total/1000:.2f} s "
         f"(sum of thread spans {span_total/1000:.1f} s)"]
for k, v in agg.most_common(10):
    lines.append(f"{v/max(total,1e-9)*100:5.1f}%  {k[:260]}")
open(os.path.join(sys.argv[2], "locks.txt"), "w").write("\n".join(lines) + "\n")
print("\n".join(lines[:4]))
