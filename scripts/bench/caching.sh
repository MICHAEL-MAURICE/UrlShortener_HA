#!/usr/bin/env bash
# Cache-layer experiments at a fixed open-loop rate (default 3000 rps), SUT pinned to cores 0-2, generator on core 3.
# Each configuration recreates the redirect replicas with the cache switches, so L1 starts empty.
#   layers      L1 on/off × Redis on/off, Zipf(1.0) over 50k links and uniform over 200k links (origin, no edge)
#   edge        edge emulator with edge caching on (s-maxage 60 s) vs off (Cache:EdgeMaxTtl=0)
#   stampede    cold caches, 100 % of reads on one key, L1 on vs off → how many store reads reach DynamoDB
#   negative    reads of codes that do not exist (uniform over 50k) → negative-cache effectiveness
#   admission   L1 hot-key admission threshold 1 / 2 / 3 at 6k rps Zipf (origin)
#   invalidation / expiry: see scripts/bench/probe_lifecycle.py (run under load)
source "$(dirname "$0")/lib.sh"
WHAT=${1:-all}; RATE=${RATE:-3000}; DUR=${DURATION:-30s}
OUT=${OUT:-$OUT_ROOT/caching/$(date -u +%Y%m%dT%H%M%SZ)}
export SUT_CPUSET=0-2 REDIRECT_CPUSET=0-2 OBS_CPUSET=3 LOADGEN_CPUSET=3 REDIRECT_REPLICAS=${REDIRECT_REPLICAS:-2}
export TRACE_SAMPLE_RATIO=${TRACE_SAMPLE_RATIO:-0.01}
mkdir -p "$OUT"; bench_build_tool
cfg() { export CACHE_LOCAL_ENABLED=$1 CACHE_REDIS_ENABLED=$2 CACHE_EDGE_MAX_TTL=${3:-00:01:00}; stack_up; }
load() { local name=$1; shift; echo "=== $name"; run_load "$OUT/$name" --scenario "$name" --rate "$RATE" --duration "$DUR" --warmup 5s \
          --metrics "$(metrics_urls)" --edge-stats "$EDGE_STATS" "$@" | grep -E "offered|read latency|status|edge hit|origin layers|cpu cores"; }

if [[ "$WHAT" == all || "$WHAT" == layers ]]; then
  cfg true true; Z=$(seed_dataset z 50000); U=$(seed_dataset u 200000)
  for c in "true true l1-redis" "false true redis-only" "true false l1-only" "false false store-only"; do
    set -- $c; cfg "$1" "$2"
    load "layers-zipf50k-$3" --target "$ORIGIN_URL" --dataset "$Z" --mix read-only --distribution zipf
    load "layers-uniform200k-$3" --target "$ORIGIN_URL" --dataset "$U" --mix read-only --distribution uniform
  done
fi
if [[ "$WHAT" == all || "$WHAT" == edge ]]; then
  Z=$(seed_dataset z 50000)
  cfg true true 00:01:00; load edge-on-zipf50k --target "$EDGE_URL" --dataset "$Z" --mix read-only --distribution zipf
  cfg true true 00:00:00; load edge-off-zipf50k --target "$EDGE_URL" --dataset "$Z" --mix read-only --distribution zipf
  cfg true true 00:01:00
fi
if [[ "$WHAT" == all || "$WHAT" == stampede ]]; then
  Z=$(seed_dataset z 50000)
  for l1 in true false; do
    cfg "$l1" true; cold_caches
    load "stampede-hotkey-l1-$l1" --target "$ORIGIN_URL" --dataset "$Z" --mix read-only --hot-key-share 1.0 --warmup 0
  done
  cfg true true
fi
if [[ "$WHAT" == all || "$WHAT" == negative ]]; then
  cfg true true
  python3 -c "import random; random.seed(7); print('\n'.join('nx'+''.join(random.choice('ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789') for _ in range(7)) for _ in range(50000)))" > "$OUT/nonexistent-50000.txt"
  load negative-uniform50k --target "$ORIGIN_URL" --dataset "$OUT/nonexistent-50000.txt" --mix read-only --distribution uniform --allow-404
  load negative-zipf50k --target "$ORIGIN_URL" --dataset "$OUT/nonexistent-50000.txt" --mix read-only --distribution zipf --allow-404
fi
if [[ "$WHAT" == all || "$WHAT" == admission ]]; then
  # L1 admission threshold (requests/s before a key is cached in-process): coverage vs scan resistance
  Z=$(seed_dataset z 50000)
  for t in 1 2 3; do
    export CACHE_HOT_KEY_THRESHOLD=$t; cfg true true
    load "admission-threshold-$t-zipf50k" --target "$ORIGIN_URL" --dataset "$Z" --mix read-only --distribution zipf --rate ${ADMISSION_RATE:-6000} --prewarm 1  # prewarm: every key once, so Redis holds the whole set and only L1 admission differs
  done
  unset CACHE_HOT_KEY_THRESHOLD; cfg true true
fi
python3 scripts/bench/summarize.py "$OUT" > "$OUT/caching.csv"
