#!/usr/bin/env bash
# Spike tests (open loop): BASE rps for 30 s → instant jump to PEAK for SPIKE_S seconds → back to BASE for 60 s.
# The per-second timeline (timeline.csv) shows latency/in-flight during the spike and the recovery time.
# Usage: scripts/bench/spike.sh NAME TARGET_URL DATASET "1000:10000 5000:20000" [extra args]
source "$(dirname "$0")/lib.sh"
NAME=$1; URL=$2; DATASET=$3; PAIRS=${4:-"1000:10000"}; shift 4 || true
OUT=${OUT:-$OUT_ROOT/spike/$(date -u +%Y%m%dT%H%M%SZ)-$NAME}
mkdir -p "$OUT"
for p in $PAIRS; do
  base=${p%%:*}; peak=${p##*:}
  echo "=== spike $base → $peak"
  run_load "$OUT/$base-to-$peak" --scenario "spike-$NAME-$base-$peak" --target "$URL" --dataset "$DATASET" --warmup 5s \
    --stages "30s:$base,0s:$peak,${SPIKE_S:-30}s:$peak,0s:$base,60s:$base" --metrics "$(metrics_urls)" --edge-stats "$EDGE_STATS" \
    --max-p95-ms 100000 --max-p99-ms 100000 "$@" | grep -E "offered|read latency|status|cpu cores"
  python3 scripts/bench/spike_recovery.py "$OUT/$base-to-$peak" "$base" "$peak" ${SPIKE_S:-30} | tee "$OUT/$base-to-$peak/recovery.txt"
done
