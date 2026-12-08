#!/usr/bin/env python3
"""summarize.py DIR [DIR...] → CSV (stdout): one row per run directory (any depth) containing summary.json,
joined with its metrics.json (Prometheus window) when present."""
import csv, glob, json, os, sys

cols = ["run", "scenario", "mode", "offered_rps", "achieved_rps", "redirects_per_second", "writes_per_second", "dropped",
        "error_rate", "timeout_rate", "not_found_on_valid_codes", "max_inflight", "p50", "p90", "p95", "p99", "p999", "max",
        "write_p95", "write_p99", "edge_hit_ratio", "gen_cpu_pct", "late_dispatch_ms", "pass",
        "host_cpu_busy", "cpu_redirect", "cpu_edge", "cpu_lb", "cpu_api", "cpu_worker", "cpu_redis", "cpu_dynamodb", "cpu_postgres",
        "cpu_redpanda", "mem_redirect_mb", "layer_local", "layer_redis", "layer_store", "redis_cmds_s", "pg_rows_inserted_s",
        "kafka_lag_max", "kafka_lag_last", "kafka_lag_growth_per_s", "events_inserted_s", "clicks_dropped_s"]
w = csv.writer(sys.stdout); w.writerow(cols)
def lag_growth(m):
    v = m.get("kafka_consumer_lag", {}).get("value")
    secs = m.get("_window_seconds") or 0
    if not v or "first" not in v or not secs: return ""
    return round((v["last"] - v["first"]) / secs, 1)
dirs = []
for root in sys.argv[1:]:
    dirs += sorted(os.path.dirname(p) for p in glob.glob(os.path.join(root, "**", "summary.json"), recursive=True))
for d in dirs:
    s = json.load(open(os.path.join(d, "summary.json")))
    m = {}
    if os.path.exists(os.path.join(d, "metrics.json")):
        mj = json.load(open(os.path.join(d, "metrics.json")))
        m = mj.get("summary", {}); m["_window_seconds"] = mj.get("window", {}).get("seconds", 0)
    def svc(name, key="cpu_cores_by_service", stat="avg"):
        v = m.get(key, {}).get(f"service={name}")
        return round(v[stat], 3) if v else ""
    def one(key, stat="avg"):
        v = m.get(key, {})
        if isinstance(v, dict) and v and "error" not in v:
            return round(sum(x[stat] for x in v.values()), 3)
        return ""
    sc = s.get("server_counters", {})
    layer = lambda l: round(sc.get(f"redirect.redirect@{l}", 0) + sc.get(f"redirect.notfound@{l}", 0))
    ev = m.get("analytics_events_s_by_result", {}).get("result=inserted")
    r, wl = s["read_latency_ms"], s["write_latency_ms"]
    mem = m.get("memory_bytes_by_service", {}).get("service=redirect")
    w.writerow([os.path.relpath(d), s["scenario"], s["config"]["mode"], s["offered_rps"], s["achieved_rps"], s["redirects_per_second"],
                s["writes_per_second"], s["dropped"], s["error_rate"], s["timeout_rate"], s["not_found_on_valid_codes"], s["max_inflight"],
                r["p50"], r["p90"], r["p95"], r["p99"], r["p999"], r["max"], wl["p95"], wl["p99"], s.get("edge_hit_ratio") or "",
                s["generator_cpu_percent"], s["late_dispatch_max_ms"], s["verdict"]["pass"],
                one("host_cpu_busy"), svc("redirect"), svc("edge"), svc("lb"), svc("api"), svc("worker"), svc("redis"), svc("dynamodb"),
                svc("postgres"), svc("redpanda"), round(mem["max"] / 1e6) if mem else "", layer("local"), layer("redis"), layer("store"),
                one("redis_commands_s"), one("pg_rows_inserted_s"), one("kafka_consumer_lag", "max"), one("kafka_consumer_lag", "last"), lag_growth(m),
                round(ev["avg"], 1) if ev else "", one("clicks_dropped_s")])
