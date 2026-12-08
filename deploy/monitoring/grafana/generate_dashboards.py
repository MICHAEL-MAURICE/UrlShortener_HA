"""Generates deploy/monitoring/grafana/dashboards/*.json. Run: python3 deploy/monitoring/grafana/generate_dashboards.py"""
import json, os

def ts(title, exprs, unit="short", w=12, h=8, stack=False):
    return {"type": "timeseries", "title": title, "gridPos": {"w": w, "h": h},
            "datasource": {"type": "prometheus", "uid": "prometheus"},
            "fieldConfig": {"defaults": {"unit": unit, "custom": {"stacking": {"mode": "normal" if stack else "none"}, "fillOpacity": 10}}, "overrides": []},
            "targets": [{"expr": e, "legendFormat": l, "refId": chr(65 + i)} for i, (e, l) in enumerate(exprs)]}

def stat(title, expr, unit="short", w=4):
    return {"type": "stat", "title": title, "gridPos": {"w": w, "h": 4}, "datasource": {"type": "prometheus", "uid": "prometheus"},
            "fieldConfig": {"defaults": {"unit": unit}, "overrides": []}, "targets": [{"expr": expr, "refId": "A"}]}

def row(title): return {"type": "row", "title": title, "gridPos": {"w": 24, "h": 1}, "collapsed": False, "panels": []}

R = "[30s]"
panels = [
    row("Overview"),
    stat("Redirects/s (302)", f'sum(rate(urlshortener_redirect_requests_total{{outcome="redirect"}}{R}))', "reqps"),
    stat("Active redirect instances", 'count(up{job="redirect"} == 1)'),
    stat("Active API instances", 'count(up{job="api"} == 1)'),
    stat("Active workers", 'count(up{job="worker"} == 1)'),
    stat("LB 5xx/s", f'sum(rate(haproxy_backend_http_responses_total{{code="5xx"}}{R}))', "reqps"),
    stat("Kafka consumer lag", 'max(urlshortener_analytics_consumer_lag)'),
    row("Throughput & errors"),
    ts("Redirect outcomes / s (origin)", [(f'sum by (outcome) (rate(urlshortener_redirect_requests_total{R}))', "{{outcome}}")], "reqps"),
    ts("LB responses / s by backend and class", [(f'sum by (proxy, code) (rate(haproxy_backend_http_responses_total{R}))', "{{proxy}} {{code}}")], "reqps"),
    ts("Load distribution: requests / s per redirect instance", [(f'sum by (instance) (rate(urlshortener_redirect_requests_total{R}))', "{{instance}}")], "reqps"),
    ts("Creates / s and quota rejections", [(f'sum(rate(urlshortener_links_created_total{R}))', "created"), (f'sum(rate(urlshortener_quota_rejections_total{R}))', "429")], "reqps"),
    row("Latency"),
    ts("Redirect server time p50/p95/p99 (ms)", [
        (f'histogram_quantile(0.5, sum by (le) (rate(urlshortener_redirect_duration_milliseconds_bucket{R})))', "p50"),
        (f'histogram_quantile(0.95, sum by (le) (rate(urlshortener_redirect_duration_milliseconds_bucket{R})))', "p95"),
        (f'histogram_quantile(0.99, sum by (le) (rate(urlshortener_redirect_duration_milliseconds_bucket{R})))', "p99")], "ms"),
    ts("HTTP server p99 by service (s)", [(f'histogram_quantile(0.99, sum by (le, job) (rate(http_server_request_duration_seconds_bucket{R})))', "{{job}}")], "s"),
    ts("DynamoDB call p95 (ms)", [(f'histogram_quantile(0.95, sum by (le, op) (rate(urlshortener_datastore_duration_milliseconds_bucket{R})))', "{{op}}")], "ms"),
    ts("Edge→origin connections (Kestrel)", [('sum by (job) (kestrel_active_connections)', "{{job}}")]),
    row("Resources (cAdvisor / node)"),
    ts("CPU cores used by service", [(f'sum by (service) (rate(container_cpu_usage_seconds_total{{service!=""}}{R}))', "{{service}}")], "short", stack=True),
    ts("Memory working set by service", [('sum by (service) (container_memory_working_set_bytes{service!=""})', "{{service}}")], "bytes"),
    ts("Host CPU utilization", [(f'1 - avg(rate(node_cpu_seconds_total{{mode="idle"}}{R}))', "busy")], "percentunit"),
    ts("Host network (bytes/s)", [(f'sum(rate(node_network_receive_bytes_total{R}))', "rx"), (f'sum(rate(node_network_transmit_bytes_total{R}))', "tx")], "Bps"),
    row(".NET runtime"),
    ts("GC collections / s", [(f'sum by (job, gc_heap_generation) (rate(dotnet_gc_collections_total{R}))', "{{job}} {{gc_heap_generation}}")]),
    ts("Allocation rate (bytes/s)", [(f'sum by (job) (rate(dotnet_gc_heap_total_allocated_bytes_total{R}))', "{{job}}")], "Bps"),
    ts("GC pause share", [(f'sum by (job) (rate(dotnet_gc_pause_time_seconds_total{R}))', "{{job}}")], "percentunit"),
    ts("Thread pool queue length / lock contention", [('sum by (job) (dotnet_thread_pool_queue_length)', "queue {{job}}"),
        (f'sum by (job) (rate(dotnet_monitor_lock_contentions_total{R}))', "contentions/s {{job}}")]),
    row("Caches"),
    ts("Origin redirects by serving layer / s", [(f'sum by (layer) (rate(urlshortener_redirect_requests_total{{outcome="redirect"}}{R}))', "{{layer}}")], "reqps", stack=True),
    ts("Redis lookups by result / s", [(f'sum by (result) (rate(urlshortener_cache_lookups_total{{layer="redis"}}{R}))', "{{result}}")], "reqps"),
    ts("Redis server: commands/s, keyspace hit ratio", [(f'sum(rate(redis_commands_processed_total{R}))', "cmds/s"),
        (f'sum(rate(redis_keyspace_hits_total{R})) / (sum(rate(redis_keyspace_hits_total{R})) + sum(rate(redis_keyspace_misses_total{R})))', "hit ratio")]),
    ts("Coalesced lookups & bulkhead rejections / s", [(f'sum(rate(urlshortener_cache_coalesced_total{R}))', "coalesced"),
        (f'sum(rate(urlshortener_datastore_bulkhead_rejections_total{R}))', "bulkhead rejections")], "reqps"),
    row("Analytics pipeline"),
    ts("Kafka consumer lag (events)", [('max by (instance) (urlshortener_analytics_consumer_lag)', "{{instance}}")]),
    ts("Events / s by result", [(f'sum by (result) (rate(urlshortener_analytics_events_total{R}))', "{{result}}")], "reqps"),
    ts("Click capture: published vs dropped / s", [(f'sum(rate(urlshortener_clicks_published_total{R}))', "published"),
        (f'sum by (reason) (rate(urlshortener_clicks_dropped_total{R}))', "dropped {{reason}}")], "reqps"),
    ts("Worker batch duration p50/p95 (ms)", [(f'histogram_quantile(0.5, sum by (le) (rate(urlshortener_analytics_batch_duration_milliseconds_bucket{R})))', "p50"),
        (f'histogram_quantile(0.95, sum by (le) (rate(urlshortener_analytics_batch_duration_milliseconds_bucket{R})))', "p95")], "ms"),
    ts("PostgreSQL commits / s, rows inserted / s", [(f'sum(rate(pg_stat_database_xact_commit{{datname="urlshortener"}}{R}))', "commits"),
        (f'sum(rate(pg_stat_database_tup_inserted{{datname="urlshortener"}}{R}))', "rows inserted")]),
    ts("Redpanda produce / fetch bytes/s", [(f'sum(rate(redpanda_kafka_request_bytes_total{{redpanda_request="produce"}}{R}))', "produce"),
        (f'sum(rate(redpanda_kafka_request_bytes_total{{redpanda_request="consume"}}{R}))', "consume")], "Bps"),
    row("Scaling"),
    ts("Redirects/s per instance vs total", [(f'sum(rate(urlshortener_redirect_requests_total{R}))', "total"),
        (f'sum(rate(urlshortener_redirect_requests_total{R})) / count(up{{job="redirect"}} == 1)', "per instance")], "reqps"),
    ts("CPU cores per redirect instance", [(f'rate(dotnet_process_cpu_time_seconds_total{{job="redirect"}}{R})', "{{instance}}")]),
]
# simple left-to-right layout
x = y = 0; rowh = 0
for p in panels:
    g = p["gridPos"]
    if p["type"] == "row" or x + g["w"] > 24:
        y += rowh; x = 0; rowh = 0
    g["x"], g["y"] = x, y
    x += g["w"]; rowh = max(rowh, g["h"])
    if p["type"] == "row": y += 1; x = 0; rowh = 0
for i, p in enumerate(panels): p["id"] = i + 1
dash = {"uid": "urlshortener-perf", "title": "URL Shortener — Performance & Scaling", "schemaVersion": 41, "version": 1,
        "refresh": "5s", "time": {"from": "now-15m", "to": "now"}, "tags": ["urlshortener", "performance"], "panels": panels}
out = os.path.join(os.path.dirname(__file__), "dashboards", "urlshortener-performance.json")
json.dump(dash, open(out, "w"), indent=1)
print("wrote", out, len(panels), "panels")
