#!/usr/bin/env bash
# One-command benchmark profiles.
#   laptop  — ~2 vCPU / 4 GB: laptop compose profile, 1 replica each, 60 s at 300 rps mixed + a short step test
#   quick   — a few minutes on a 4+ vCPU machine: stress sweep through the edge up to 10k rps
#   full    — everything in docs/benchmarking.md (hours): baseline, stress, caching, analytics, scaling, spike, soak, chaos
source "$(dirname "$0")/lib.sh"
P=${1:-laptop}
case $P in
  laptop)
    export COMPOSE_FILES="-f docker-compose.yml -f deploy/compose/laptop.yml" LOADGEN_CPUSET="" OTEL_ENDPOINT= TRACE_SAMPLE_RATIO=0.01
    ./scripts/bench/prereqs.sh || exit 1
    bench_build_tool
    docker compose $COMPOSE_FILES up -d --build --wait
    OUT=$OUT_ROOT/laptop/$(date -u +%Y%m%dT%H%M%SZ)
    mkdir -p "$OUT"
    dotnet "$TOOL" run --out "$OUT/create" --scenario create --create-links 500 --mode closed --vus 1 --duration 1s --warmup 0 >/dev/null
    dotnet "$TOOL" run --out "$OUT/mixed-300" --scenario laptop-mixed --dataset "$OUT/create/dataset.txt" --rate 300 --duration 60s --mix mixed
    for r in 200 500 1000 2000; do
      dotnet "$TOOL" run --out "$OUT/step-$r" --scenario laptop-step-$r --dataset "$OUT/create/dataset.txt" --rate $r --duration 20s --mix read-only | grep -E "offered|latency|verdict"
    done
    python3 scripts/bench/summarize.py "$OUT" | python3 scripts/bench/table.py | cut -c1-160 ;;
  quick)
    stack_up; D=$(seed_dataset z 50000)
    STEP_DURATION=20s ./scripts/bench/stress.sh quick-edge "$EDGE_URL" "$D" "1000 2500 5000 7500 10000" --mix mixed ;;
  full)
    ./scripts/bench/baseline.sh historical 3; ./scripts/bench/baseline.sh isolated 3
    D=$(seed_dataset z 50000)
    ./scripts/bench/stress.sh edge-mixed "$EDGE_URL" "$D" "" --mix mixed
    ./scripts/bench/caching.sh all; ./scripts/bench/analytics.sh "1 2 4 8" 300000
    ./scripts/bench/scaling.sh fixed "1 2 4 8"; ./scripts/bench/scaling.sh expansion "1 2 4 8"
    ./scripts/bench/spike.sh edge "$EDGE_URL" "$D" "1000:10000 5000:20000"
    ./scripts/bench/soak.sh 5000 15m; ./scripts/bench/chaos.sh
    python3 scripts/bench/report.py ;;
esac
