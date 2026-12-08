#!/usr/bin/env bash
# Controlled failure injection under load (isolated local stack only — never point this at shared infrastructure).
# For each experiment: steady open-loop load for PRE s → inject failure → hold FAIL_S s → recover → POST s.
# The per-second timeline shows availability, status codes and recovery. A 404 for an existing code is flagged
# by the load tool as a correctness error (verdict "404 for codes that exist").
# Usage: scripts/bench/chaos.sh [experiment ...]   (default: all)
# Experiments: redis-down kafka-down worker-down redirect-kill api-kill postgres-down dynamodb-down
#              dynamodb-latency redis-partition redirect-restart
source "$(dirname "$0")/lib.sh"
EXPS=${*:-"redis-down kafka-down worker-down redirect-kill api-kill postgres-down dynamodb-down dynamodb-latency redis-partition redirect-restart"}
RATE=${RATE:-2000}; PRE=${PRE:-20}; FAIL_S=${FAIL_S:-30}; POST=${POST:-40}
OUT=${OUT:-$OUT_ROOT/chaos/$(date -u +%Y%m%dT%H%M%SZ)}
export SUT_CPUSET=0-2 REDIRECT_CPUSET=0-2 OBS_CPUSET=3 LOADGEN_CPUSET=3 REDIRECT_REPLICAS=${REDIRECT_REPLICAS:-2} TRACE_SAMPLE_RATIO=0.01
mkdir -p "$OUT"; bench_build_tool; stack_up
DATASET=$(seed_dataset z 50000)
cid() { dc ps -q "$1" | head -1; }
netem() { docker run --rm --net "container:$(cid "$1")" --cap-add NET_ADMIN nicolaka/netshoot:v0.13 tc qdisc "$2" dev eth0 root netem delay "${3:-100ms}" 2>&1 | head -2; }
inject() {
  case $1 in
    redis-down) dc stop redis ;;
    kafka-down) dc stop redpanda ;;
    worker-down) dc stop worker ;;
    redirect-kill) docker kill "$(cid redirect)" >/dev/null ;;
    api-kill) docker kill "$(cid api)" >/dev/null ;;
    postgres-down) dc stop postgres ;;
    dynamodb-down) dc stop dynamodb ;;
    dynamodb-latency) netem dynamodb add 150ms ;;
    redis-partition) REDIS_IP=$(docker inspect "$(cid redis)" --format "{{(index .NetworkSettings.Networks \"urlshortener_default\").IPAddress}}")
                     docker network disconnect urlshortener_default "$(cid redis)" ;;
    redirect-restart) dc restart redirect >/dev/null ;;
  esac
}
recover() {
  case $1 in
    redis-down) dc start redis ;;
    kafka-down) dc start redpanda ;;
    worker-down) dc start worker ;;
    redirect-kill|api-kill|redirect-restart) dc up -d --wait redirect api >/dev/null 2>&1 ;;
    postgres-down) dc start postgres ;;
    dynamodb-down) dc start dynamodb ;;
    dynamodb-latency) netem dynamodb del ;;
    # reconnect with the compose service alias and the same address; without --alias the name "redis" stops resolving
    redis-partition) docker network connect --alias redis --ip "$REDIS_IP" urlshortener_default "$(cid redis)" ;;
  esac
}
for e in $EXPS; do
  echo "=== chaos: $e"
  d="$OUT/$e"; mkdir -p "$d"
  total=$((PRE + FAIL_S + POST))
  echo "{\"experiment\": \"$e\", \"rate\": $RATE, \"pre_s\": $PRE, \"fail_s\": $FAIL_S, \"post_s\": $POST, \"inject_s\": $((5 + PRE)), \"recover_s\": $((5 + PRE + FAIL_S))}" > "$d/chaos.json"
  # mixed workload through the LB (origin) so dependency failures are not hidden by the edge cache
  run_load "$d" --scenario "chaos-$e" --target "$ORIGIN_URL" --api "$EDGE_URL" --dataset "$DATASET" --rate "$RATE" \
    --duration "${total}s" --warmup 5s --mix mixed --distribution zipf --metrics "$(metrics_urls)" --timeout 3s \
    --max-p95-ms 100000 --max-p99-ms 100000 --max-error-rate 1 > "$d/load.out" 2>&1 &
  lp=$!
  sleep $((5 + PRE)); t_inject=$(date +%s.%N); inject "$e" >> "$d/events.log" 2>&1; echo "inject $t_inject" >> "$d/events.log"
  sleep "$FAIL_S"; t_recover=$(date +%s.%N); recover "$e" >> "$d/events.log" 2>&1; echo "recover $t_recover" >> "$d/events.log"
  wait $lp
  grep -E "offered|status|verdict" "$d/load.out"
  python3 scripts/bench/chaos_analysis.py "$d" "$PRE" "$FAIL_S" | tee "$d/analysis.txt"
  stack_up   # make sure everything is back before the next experiment
done
