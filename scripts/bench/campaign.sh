#!/usr/bin/env bash
# Runs the remaining phase-2 experiments in sequence (each step logs to results/campaign-<ts>.log).
# Usage: scripts/bench/campaign.sh [step ...]   (default: all, in the order below)
source "$(dirname "$0")/lib.sh"
STEPS=${*:-"correctness admission lifecycle k6 scaling-fixed scaling-expansion api-scaling spike chaos distributed soak knee"}
step() { echo; echo "##### $(date -u +%FT%TZ) $1"; }
reset_env() { unset CACHE_LOCAL_ENABLED CACHE_REDIS_ENABLED CACHE_EDGE_MAX_TTL CACHE_HOT_KEY_THRESHOLD REDIRECT_CPUS
  export SUT_CPUSET=0-2 REDIRECT_CPUSET=0-2 OBS_CPUSET=3 LOADGEN_CPUSET=3 REDIRECT_REPLICAS=2 API_REPLICAS=1 WORKER_REPLICAS=1 TRACE_SAMPLE_RATIO=0.01; }
for s in $STEPS; do
  reset_env
  case $s in
    correctness) step "analytics correctness (kills + replay)"; stack_up; ./scripts/bench/analytics_correctness.sh 200000 5000 2 ;;
    admission) step "caching: admission threshold (prewarmed)"; ./scripts/bench/caching.sh admission ;;
    lifecycle) step "lifecycle probe under 3k rps background load"
      stack_up; O=$OUT_ROOT/caching/$(date -u +%Y%m%dT%H%M%SZ)-lifecycle; mkdir -p "$O"; write_env "$O"
      (run_load "$O/background-load" --scenario lifecycle-bg --target "$EDGE_URL" --dataset "$OUT_ROOT/datasets/z-50000.txt" \
         --rate 3000 --duration 150s --warmup 5s --mix mixed --distribution zipf --max-p95-ms 100000 --max-p99-ms 100000 >/dev/null 2>&1 &)
      sleep 8; python3 scripts/bench/probe_lifecycle.py --edge "$EDGE_URL" --origin "$ORIGIN_URL" --api "$EDGE_URL" --out "$O" | tail -15
      until [ -f "$O/background-load/exit-code.txt" ]; do sleep 2; done ;;
    k6) step "k6 cross-check"; stack_up; ./scripts/bench/k6-crosscheck.sh "$EDGE_URL" "$OUT_ROOT/datasets/z-50000.txt" "2000 5000 8000" 30s ;;
    scaling-fixed) step "redirect scaling, fixed resources"; unset SUT_CPUSET REDIRECT_CPUSET; ./scripts/bench/scaling.sh fixed "1 2 4 8" ;;
    scaling-expansion) step "redirect scaling, resource expansion"; unset SUT_CPUSET REDIRECT_CPUSET; ./scripts/bench/scaling.sh expansion "1 2 4 8" ;;
    api-scaling) step "API scaling (write-only)"
      O=$OUT_ROOT/scaling/$(date -u +%Y%m%dT%H%M%SZ)-api; mkdir -p "$O"
      for n in 1 2 4; do export API_REPLICAS=$n; stack_up
        OUT="$O/n$n" STOP_AFTER_FAILS=2 ./scripts/bench/stress.sh "api-n$n" "$EDGE_URL" "$OUT_ROOT/datasets/z-50000.txt" "100 200 300 400 600" --mix write-only | tail -7
      done ;;
    spike) step "spike"; stack_up; ./scripts/bench/spike.sh edge "$EDGE_URL" "$OUT_ROOT/datasets/z-50000.txt" "1000:10000 5000:20000" --mix mixed --distribution zipf ;;
    chaos) step "chaos"; ./scripts/bench/chaos.sh ${CHAOS_EXPS:-} ;;
    distributed) step "distributed (local, 2 generator processes)"; stack_up
      GENERATOR_CPUSETS="2 3" ./scripts/bench/distributed.sh 8000 30s "$EDGE_URL" "$OUT_ROOT/datasets/z-50000.txt" --mix mixed --distribution zipf ;;
    soak) step "soak"; for d in 5m 15m 30m; do ./scripts/bench/soak.sh 5000 $d | tail -25; done ;;
    knee) step "knee repetitions (3x)"; stack_up
      for rep in 1 2 3; do
        ./scripts/bench/stress.sh "final-edge-mixed-r$rep" "$EDGE_URL" "$OUT_ROOT/datasets/z-50000.txt" "5000 7500 10000 12500" --mix mixed --distribution zipf | tail -6
        ./scripts/bench/stress.sh "final-origin-mixed-r$rep" "$ORIGIN_URL" "$OUT_ROOT/datasets/z-50000.txt" "2500 5000 7500" --mix mixed --distribution zipf | tail -5
      done ;;
  esac
done
reset_env; stack_up; echo "##### $(date -u +%FT%TZ) CAMPAIGN DONE"
