#!/usr/bin/env bash
# Telemetry overhead: same open-loop workload with trace sampling 1.0, 0.01 and with OTLP export disabled.
# Reports redirect-tier CPU per 1,000 requests and latency. Usage: scripts/bench/telemetry.sh [RATE] [URL]
source "$(dirname "$0")/lib.sh"
RATE=${1:-5000}; URL=${2:-$ORIGIN_URL}
OUT=${OUT:-$OUT_ROOT/profiling/$(date -u +%Y%m%dT%H%M%SZ)-telemetry-overhead}
export SUT_CPUSET=0-2 REDIRECT_CPUSET=0-2 OBS_CPUSET=3 LOADGEN_CPUSET=3 REDIRECT_REPLICAS=2
D=$(seed_dataset z 50000); mkdir -p "$OUT"
for cfg in "1.0 http://aspire-dashboard:18889 sample-1.0" "0.01 http://aspire-dashboard:18889 sample-0.01" "0.01 - otlp-off"; do
  set -- $cfg; export TRACE_SAMPLE_RATIO=$1
  if [ "$2" == "-" ]; then export OTEL_ENDPOINT=""; else export OTEL_ENDPOINT=$2; fi
  stack_up; wait_lag_zero
  for rep in 1 2; do
    run_load "$OUT/$3-r$rep" --scenario "telemetry-$3" --target "$URL" --dataset "$D" --mix mixed --distribution zipf --rate "$RATE" --duration 30s \
      --metrics "$(metrics_urls)" | grep -E "read latency|cpu cores"
  done
done
unset OTEL_ENDPOINT; export TRACE_SAMPLE_RATIO=1.0
python3 scripts/bench/summarize.py "$OUT" > "$OUT/telemetry.csv"
python3 - "$OUT/telemetry.csv" <<'PY'
import csv, sys
for r in csv.DictReader(open(sys.argv[1])):
    rps = float(r["achieved_rps"]) or 1
    print(f'{r["scenario"]:24} p50 {r["p50"]:>7} p95 {r["p95"]:>7} p99 {r["p99"]:>8}  redirect cores {r["cpu_redirect"]:>6} → {float(r["cpu_redirect"] or 0)/rps*1000*1000:.1f} ms CPU per 1k req')
PY
