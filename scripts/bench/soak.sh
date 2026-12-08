#!/usr/bin/env bash
# Soak: constant open-loop load for DURATION through the edge with the full pipeline (worker on), mixed 100:1 workload.
# Afterwards soak_analysis.py reports per-minute latency, memory/GC/thread-pool trends, Kafka lag trend, DB growth.
# Usage: scripts/bench/soak.sh RATE DURATION   e.g. scripts/bench/soak.sh 6000 15m
source "$(dirname "$0")/lib.sh"
RATE=${1:-5000}; DUR=${2:-5m}
OUT=${OUT:-$OUT_ROOT/soak/$(date -u +%Y%m%dT%H%M%SZ)-$RATE-$DUR}
export SUT_CPUSET=0-2 REDIRECT_CPUSET=0-2 OBS_CPUSET=3 LOADGEN_CPUSET=3 TRACE_SAMPLE_RATIO=${TRACE_SAMPLE_RATIO:-0.01}
mkdir -p "$OUT"; bench_build_tool; stack_up
DATASET=$(seed_dataset z 50000)
dc exec -T postgres psql -U app -d urlshortener -At -c "select pg_database_size('urlshortener'), (select count(*) from raw_clicks)" > "$OUT/db-before.txt"
run_load "$OUT" --scenario "soak-$RATE-$DUR" --target "$EDGE_URL" --dataset "$DATASET" --rate "$RATE" --duration "$DUR" --warmup 10s \
  --mix mixed --distribution zipf --metrics "$(metrics_urls)" --edge-stats "$EDGE_STATS" | grep -E "offered|latency|status|verdict|cpu"
dc exec -T postgres psql -U app -d urlshortener -At -c "select pg_database_size('urlshortener'), (select count(*) from raw_clicks)" > "$OUT/db-after.txt"
docker system df -v --format '{{json .}}' > "$OUT/docker-df.json" 2>/dev/null || true
python3 scripts/bench/soak_analysis.py "$OUT" | tee "$OUT/analysis.txt"
