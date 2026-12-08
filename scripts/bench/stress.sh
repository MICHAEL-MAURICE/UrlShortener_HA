#!/usr/bin/env bash
# Progressive open-loop load: steps through RATES (requests/s) until a step violates thresholds twice in a row.
# Usage: scripts/bench/stress.sh NAME TARGET_URL DATASET_FILE ["1000 5000 10000 ..."] [extra load-tool args...]
# Env: STEP_DURATION (default 30s), WARMUP (default 5s), MAX_P95_MS (100), MAX_P99_MS (250), STOP_AFTER_FAILS (2)
source "$(dirname "$0")/lib.sh"
NAME=$1; URL=$2; DATASET=$3; RATES=${4:-"1000 5000 10000 15000 20000 25000 30000 40000 50000"}; shift 4 || true
OUT=${OUT:-$OUT_ROOT/stress/$(date -u +%Y%m%dT%H%M%SZ)-$NAME}
fails=0
mkdir -p "$OUT"
for r in $RATES; do
  [ "${DRAIN_BETWEEN_STEPS:-1}" == "1" ] && wait_lag_zero
  echo "=== $NAME @ $r rps"
  run_load "$OUT/rate-$r" --scenario "$NAME-$r" --target "$URL" --dataset "$DATASET" --rate "$r" \
    --duration "${STEP_DURATION:-30s}" --warmup "${WARMUP:-5s}" --metrics "$(metrics_urls)" --edge-stats "$EDGE_STATS" \
    --max-p95-ms "${MAX_P95_MS:-100}" --max-p99-ms "${MAX_P99_MS:-250}" "$@" | grep -E "offered|read latency|write latency|status|verdict|cpu cores|host core"
  if [ "$(cat "$OUT/rate-$r/exit-code.txt")" != "0" ]; then fails=$((fails+1)); else fails=0; fi
  [ "$fails" -ge "${STOP_AFTER_FAILS:-2}" ] && { echo "stopping: $fails consecutive failing steps"; break; }
done
python3 scripts/bench/summarize.py "$OUT" > "$OUT/steps.csv" && python3 scripts/bench/table.py < "$OUT/steps.csv" | cut -c1-220
