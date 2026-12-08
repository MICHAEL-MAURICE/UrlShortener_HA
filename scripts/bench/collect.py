#!/usr/bin/env python3
"""Collects infrastructure/application metrics for one benchmark window from Prometheus.

usage: collect.py --start <unix> --end <unix> --out <dir> [--prom http://localhost:9090]
Writes metrics.json (averages/maxima over the window) and resources.csv (per-step series).
Requires the compose 'monitoring' profile (Prometheus + cAdvisor + node-exporter + exporters).
"""
import argparse, json, os, urllib.parse, urllib.request

ap = argparse.ArgumentParser()
ap.add_argument("--start", type=float, required=True)
ap.add_argument("--end", type=float, required=True)
ap.add_argument("--out", required=True)
ap.add_argument("--prom", default="http://localhost:9090")
ap.add_argument("--step", default="2")
a = ap.parse_args()
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

def q(expr):
    url = f"{a.prom}/api/v1/query_range?" + urllib.parse.urlencode({"query": expr, "start": a.start, "end": a.end, "step": a.step})
    try:
        data = json.load(opener.open(url, timeout=30))["data"]["result"]
    except Exception as e:  # noqa: BLE001
        return {"error": str(e)}
    out = {}
    for r in data:
        label = ",".join(f"{k}={v}" for k, v in sorted(r["metric"].items())) or "value"
        vals = [float(v[1]) for v in r["values"] if v[1] not in ("NaN", "+Inf", "-Inf")]
        if vals:
            out[label] = {"avg": round(sum(vals) / len(vals), 4), "max": round(max(vals), 4), "first": round(vals[0], 4), "last": round(vals[-1], 4),
                          "series": [(int(float(t)), round(float(v), 4)) for t, v in r["values"] if v not in ("NaN", "+Inf", "-Inf")]}
    return out

W = "[10s]"
queries = {
    "cpu_cores_by_service": f'sum by (service) (rate(container_cpu_usage_seconds_total{{service!=""}}{W}))',
    "memory_bytes_by_service": 'sum by (service) (container_memory_working_set_bytes{service!=""})',
    "host_cpu_busy_by_core": f'1 - avg by (cpu) (rate(node_cpu_seconds_total{{mode="idle"}}{W}))',
    "host_cpu_busy": f'1 - avg(rate(node_cpu_seconds_total{{mode="idle"}}{W}))',
    "host_net_rx_bytes_s": f'sum(rate(node_network_receive_bytes_total{{device!~"lo|veth.*|docker.*|br-.*"}}{W}))',
    "container_net_rx_bytes_s": f'sum(rate(container_network_receive_bytes_total{{service!=""}}{W}))',
    "host_disk_write_bytes_s": f'sum(rate(node_disk_written_bytes_total{W}))',
    "redis_commands_s": f'sum(rate(redis_commands_processed_total{W}))',
    "redis_memory_bytes": 'sum(redis_memory_used_bytes)',
    "redis_keyspace_hit_ratio": f'sum(rate(redis_keyspace_hits_total{W})) / clamp_min(sum(rate(redis_keyspace_hits_total{W})) + sum(rate(redis_keyspace_misses_total{W})), 1)',
    "pg_commits_s": f'sum(rate(pg_stat_database_xact_commit{{datname="urlshortener"}}{W}))',
    "pg_rows_inserted_s": f'sum(rate(pg_stat_database_tup_inserted{{datname="urlshortener"}}{W}))',
    "pg_connections": 'sum(pg_stat_database_numbackends{datname="urlshortener"})',
    "kafka_consumer_lag": 'max(urlshortener_analytics_consumer_lag)',
    "analytics_events_s_by_result": f'sum by (result) (rate(urlshortener_analytics_events_total{W}))',
    "clicks_published_s": f'sum(rate(urlshortener_clicks_published_total{W}))',
    "clicks_dropped_s": f'sum by (reason) (rate(urlshortener_clicks_dropped_total{W}))',
    "redirects_s_by_layer": f'sum by (layer, outcome) (rate(urlshortener_redirect_requests_total{W}))',
    "redirect_server_p99_ms": f'histogram_quantile(0.99, sum by (le) (rate(urlshortener_redirect_duration_milliseconds_bucket{W})))',
    "dynamodb_p95_ms": f'histogram_quantile(0.95, sum by (le, op) (rate(urlshortener_datastore_duration_milliseconds_bucket{W})))',
    "gc_collections_s_by_job": f'sum by (job) (rate(dotnet_gc_collections_total{W}))',
    "alloc_bytes_s_by_job": f'sum by (job) (rate(dotnet_gc_heap_total_allocated_bytes_total{W}))',
    "gc_pause_share_by_job": f'sum by (job) (rate(dotnet_gc_pause_time_seconds_total{W}))',
    "threadpool_queue_by_job": 'sum by (job) (dotnet_thread_pool_queue_length)',
    "threadpool_threads_by_job": 'sum by (job) (dotnet_thread_pool_thread_count)',
    "lock_contentions_s_by_job": f'sum by (job) (rate(dotnet_monitor_lock_contentions_total{W}))',
    "lb_responses_s_by_backend_code": f'sum by (proxy, code) (rate(haproxy_backend_http_responses_total{W}))',
    "lb_requests_s_by_server": f'sum by (proxy, server) (rate(haproxy_server_http_responses_total{W}))',
    "active_redirect_instances": 'count(up{job="redirect"} == 1)',
    "active_workers": 'count(up{job="worker"} == 1)',
}
os.makedirs(a.out, exist_ok=True)
result = {"window": {"start": a.start, "end": a.end, "seconds": a.end - a.start}, "metrics": {k: q(v) for k, v in queries.items()}}
# compact summary without series
summary = {k: {lab: {kk: vv for kk, vv in st.items() if kk != "series"} for lab, st in v.items()} if isinstance(v, dict) else v
           for k, v in result["metrics"].items()}
json.dump({"window": result["window"], "summary": summary}, open(os.path.join(a.out, "metrics.json"), "w"), indent=1)
with open(os.path.join(a.out, "resources.csv"), "w") as f:
    f.write("metric,label,unix_time,value\n")
    for k, v in result["metrics"].items():
        if not isinstance(v, dict) or "error" in v: continue
        for lab, st in v.items():
            for t, val in st["series"]:
                f.write(f'{k},"{lab}",{t},{val}\n')
cpu = summary.get("cpu_cores_by_service", {})
print("  cpu cores avg by service:", ", ".join(f"{k.split('=')[1]}={v['avg']:.2f}" for k, v in sorted(cpu.items(), key=lambda kv: -kv[1]['avg'])[:9]))
core = summary.get("host_cpu_busy_by_core", {})
print("  host core busy avg:", ", ".join(f"{k.split('=')[1]}={v['avg']:.0%}" for k, v in sorted(core.items())))
