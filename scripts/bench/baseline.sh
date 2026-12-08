#!/usr/bin/env bash
# Baseline benchmarks.
#   historical  — repeats the phase-1 scenarios under phase-1 conditions: no CPU pinning, closed loop, 64 VUs, 20 s,
#                 2,000 links created through the API, 100:1 mix, Zipf(1.0), viral = 90 % of reads on one key,
#                 cold (edge purged + Redis link keys deleted + L1 expired) and warm (every key read twice first),
#                 edge (2 redirect replicas) and origin (1 redirect replica; now reached through HAProxy).
#   isolated    — same workloads with the SUT pinned to cores 0-2 and the generator to core 3 (cleaner numbers).
# Usage: scripts/bench/baseline.sh [historical|isolated] [repetitions]
# Env: ONLY (regex on run name, e.g. "edge-viral-cold"), REP_FROM (first repetition number, default 1; use with
#      OUT=<existing dir> to add a repetition without touching earlier ones)
source "$(dirname "$0")/lib.sh"
MODE=${1:-historical}; REPS=${2:-3}
OUT=${OUT:-$OUT_ROOT/baseline/$(date -u +%Y%m%dT%H%M%SZ)-$MODE}
if [ "$MODE" == "historical" ]; then
  export SUT_CPUSET=0-3 REDIRECT_CPUSET=0-3 OBS_CPUSET=0-3 LOADGEN_CPUSET=""
else
  export SUT_CPUSET=0-2 REDIRECT_CPUSET=0-2 OBS_CPUSET=3 LOADGEN_CPUSET=3
fi
export TRACE_SAMPLE_RATIO=${TRACE_SAMPLE_RATIO:-1.0}
bench_build_tool
mkdir -p "$OUT"
DATASET="$OUT/dataset-2000.txt"

for target in edge origin; do
  [ -n "${ONLY:-}" ] && ! [[ "$ONLY" =~ ^$target ]] && continue
  # historical mode keeps the phase-1 path (localhost → docker-proxy); isolated mode addresses containers directly
  if [ "$MODE" == "historical" ]; then E=http://localhost:8080; O=http://localhost:8081; else E=$EDGE_URL; O=$ORIGIN_URL; fi
  if [ "$target" == "edge" ]; then export REDIRECT_REPLICAS=2; URL=$E; else export REDIRECT_REPLICAS=1; URL=$O; fi
  stack_up
  if [ ! -s "$DATASET" ]; then
    dotnet "$TOOL" run --out "$OUT/create" --scenario create-dataset --create-links 2000 --mode closed --vus 1 --duration 1s --warmup 0 --target "$URL" >/dev/null
    cp "$OUT/create/dataset.txt" "$DATASET"
  fi
  for scenario in mixed viral; do
    hot=0; [ "$scenario" == "viral" ] && hot=0.9
    for cache in cold warm; do
      for rep in $(seq "${REP_FROM:-1}" "$REPS"); do
        name="$target-$scenario-$cache-r$rep"
        [ -n "${ONLY:-}" ] && ! [[ "$name" =~ $ONLY ]] && continue
        [ -e "$OUT/$name" ] && { echo "exists, skipping: $OUT/$name"; continue; }
        echo "=== $name"
        wait_lag_zero
        if [ "$cache" == "cold" ]; then cold_caches; extra=(); else extra=(--prewarm 2); fi
        run_load "$OUT/$name" --scenario "$name" --mode closed --vus 64 --duration 20s --warmup 0 --target "$URL" --api "$E" \
          --dataset "$DATASET" --mix mixed --distribution zipf --zipf-s 1.0 --hot-key-share "$hot" --metrics "$(metrics_urls)" \
          --edge-stats "$E/_edge/stats" "${extra[@]}" | grep -E "offered|read latency|write latency|status|edge hit|origin layers|cpu cores"
      done
    done
  done
done
echo "results: $OUT"
