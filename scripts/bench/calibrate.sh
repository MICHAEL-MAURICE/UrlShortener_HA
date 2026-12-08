#!/usr/bin/env bash
# Load-generator capacity calibration: drive a near-free endpoint (HAProxy's own /healthz, answered by the LB
# without touching any app) at increasing open-loop rates with the generator pinned to LOADGEN_CPUSET. The highest
# rate it sustains with low added latency is the ceiling above which results measure the generator, not the SUT.
source "$(dirname "$0")/lib.sh"
OUT=${OUT:-$OUT_ROOT/calibration/$(date -u +%Y%m%dT%H%M%SZ)-cpuset${LOADGEN_CPUSET:-all}}
RATES=${RATES:-"5000 10000 20000 30000 40000 60000"}
mkdir -p "$OUT"; echo healthz > "$OUT/dataset.txt"
bench_build_tool
for r in $RATES; do
  run_load "$OUT/rate-$r" --scenario calibrate-$r --target http://localhost:8404 --dataset "$OUT/dataset.txt" --mix read-only \
    --rate "$r" --duration ${DURATION:-15s} --allow-404 --max-p95-ms 10 --max-error-rate 1 | grep -E "offered|read latency|generator_cpu"
done
