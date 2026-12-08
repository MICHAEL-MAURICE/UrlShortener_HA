#!/usr/bin/env bash
# Shared benchmark functions. Source it: source scripts/bench/lib.sh
# Configuration (environment variables, all optional):
#   TARGET        redirect entry point            (default http://localhost:8080 = edge emulator)
#   API           API entry point                 (default http://localhost:8080)
#   LOADGEN_CPUSET  CPUs for the load generator   (default 3; "" = no pinning)
#   OUT_ROOT      results root                    (default results)
#   REDIRECT_REPLICAS / API_REPLICAS / WORKER_REPLICAS, SUT_CPUSET, REDIRECT_CPUSET, REDIRECT_CPUS, OBS_CPUSET,
#   TRACE_SAMPLE_RATIO, OTEL_ENDPOINT              (passed to docker compose)
set -uo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../lib/common.sh"
cd "$ROOT"
# Benchmarks address containers by IP: publishing through localhost goes via Docker's userland docker-proxy, which
# measured ~40 % of a core at 10k rps outside every container cgroup (a harness artifact, absent in production).
EDGE_URL=${EDGE_URL:-http://172.30.0.10:8080}       # edge emulator (static IP in docker-compose.yml)
ORIGIN_URL=${ORIGIN_URL:-http://172.30.0.11:8081}   # HAProxy → redirect replicas (no edge cache)
EDGE_STATS=${EDGE_STATS:-$EDGE_URL/_edge/stats}
TARGET=${TARGET:-$EDGE_URL}
API=${API:-$EDGE_URL}
LOADGEN_CPUSET=${LOADGEN_CPUSET-3}
OUT_ROOT=${OUT_ROOT:-results}
TOOL="tools/UrlShortener.LoadTest/bin/Release/net10.0/UrlShortener.LoadTest.dll"
COMPOSE_FILES=${COMPOSE_FILES:-"-f docker-compose.yml -f deploy/compose/bench.yml"}

dc() { docker compose $COMPOSE_FILES --profile monitoring "$@"; }

bench_build_tool() { dotnet build tools/UrlShortener.LoadTest -c Release -v q 2>&1 | grep -E "error|Build succeeded" | tail -1; }

pin() { if [ -n "$LOADGEN_CPUSET" ]; then taskset -c "$LOADGEN_CPUSET" "$@"; else "$@"; fi; }

# stack_up: (re)creates services with the current env (replica counts, cpusets) and waits for LB membership.
# If any container was (re)created, warm_stack runs: freshly started JVM (DynamoDB Local) and .NET processes are
# measurably slower for ~1 minute (observed: DynamoDB Local write timeouts right after recreation).
stack_up() {
  local before; before=$(dc ps -q 2>/dev/null | sort | md5sum)
  dc up -d --wait --wait-timeout 300 >/dev/null 2>&1 || dc up -d --wait --wait-timeout 300 2>&1 | tail -3
  local want=${REDIRECT_REPLICAS:-2}
  for _ in $(seq 1 60); do
    local up; up=$(curl -s --noproxy '*' 'localhost:8404/stats;csv' | awk -F, '$1=="redirect" && $2!="BACKEND" && $18=="UP"' | wc -l)
    [ "$up" -ge "$want" ] && break; sleep 1
  done
  [ "$before" != "$(dc ps -q 2>/dev/null | sort | md5sum)" ] && [ "${SKIP_WARM:-0}" != 1 ] && warm_stack
  return 0
}

# warm_stack: 30 s of low-rate mixed traffic (edge and origin), results discarded.
warm_stack() {
  local ds="$OUT_ROOT/datasets/z-50000.txt"
  [ -s "$ds" ] || return 0
  echo "warming stack (30 s, discarded)…" >&2
  pin dotnet "$TOOL" run --out /tmp/warm-stack-edge --target "$EDGE_URL" --api "$EDGE_URL" --dataset "$ds" --rate 1500 --duration 15s --warmup 0 --mix mixed >/dev/null 2>&1
  pin dotnet "$TOOL" run --out /tmp/warm-stack-origin --target "$ORIGIN_URL" --api "$EDGE_URL" --dataset "$ds" --rate 1500 --duration 15s --warmup 0 --mix mixed >/dev/null 2>&1
}

replica_ips() { for c in $(dc ps -q "$1"); do docker inspect "$c" --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}'; done; }
metrics_urls() { replica_ips redirect | sed 's|$|:8080/metrics|; s|^|http://|' | paste -sd, -; }

# cold_caches: purge the edge, delete Redis link entries, and wait for in-process L1 entries (5 s TTL) to expire.
cold_caches() {
  curl -s --noproxy '*' -o /dev/null -X POST "$EDGE_URL/_edge/invalidate" -H 'authorization: Bearer local-purge-token' \
       -H 'content-type: application/json' -d '{"paths":["/*"]}'
  dc exec -T redis sh -c "redis-cli --scan --pattern 'us:l:*' | xargs -r -n 1000 redis-cli del >/dev/null" 2>/dev/null
  sleep 6
}

# seed_dataset NAME COUNT → prints dataset file path (reuses an existing file if the store still holds it).
seed_dataset() {
  local name=$1 count=$2 file="$OUT_ROOT/datasets/$1-$2.txt"
  # wait for the origin first: a stack that is still starting must not trigger a re-seed against a down store
  for _ in $(seq 1 120); do curl -s --noproxy '*' -o /dev/null -f "$ORIGIN_URL/healthz/ready" && break; sleep 1; done
  if [ ! -s "$file" ] || ! curl -s --noproxy '*' -o /dev/null -w '%{http_code}' "$ORIGIN_URL/$(head -1 "$file")" | grep -q 302; then
    dotnet "$TOOL" seed --count "$count" --prefix "$name" --out "$file" >&2
  fi
  echo "$file"
}

# wait_lag_zero [max_seconds]: lets the analytics worker drain the backlog left by a previous run, so its CPU use
# does not bias the next measurement. Skipped when no worker is running.
wait_lag_zero() {
  [ -z "$(dc ps -q worker 2>/dev/null)" ] && return 0
  local max=${1:-600} t=0 lag
  while [ $t -lt "$max" ]; do
    lag=$(dc exec -T redpanda rpk group describe analytics-aggregator 2>/dev/null | awk '/^TOTAL-LAG/{print $2}')
    [ "${lag:-0}" -le 1000 ] 2>/dev/null && return 0
    sleep 5; t=$((t+5))
  done
  echo "warning: analytics lag still ${lag} after ${max}s" >&2
}

# reset_consumer_to_end: skip an already-processed backlog (e.g. after a full-topic replay test). Stops the workers,
# waits until the consumer group is Empty (a group with members cannot be seeked), seeks to the end, restarts.
reset_consumer_to_end() {
  dc stop worker >/dev/null 2>&1
  for _ in $(seq 1 60); do
    st=$(dc exec -T redpanda rpk group describe analytics-aggregator 2>/dev/null | awk '/^STATE/{print $2}')
    [ "$st" == "Empty" ] || [ "$st" == "Dead" ] && break; sleep 1
  done
  dc exec -T redpanda rpk group seek analytics-aggregator --to end >/dev/null 2>&1
  dc start worker >/dev/null 2>&1
}

# run_load OUT_DIR [load tool run args...]  — pinned run + Prometheus collection for the exact window.
run_load() {
  local out=$1; shift
  mkdir -p "$out"
  write_env "$out"
  { printf 'dotnet %s run --out %s' "$TOOL" "$out"; printf ' %q' "$@"; echo; } > "$out/command.txt"
  env | grep -E '^(REDIRECT_|API_|WORKER_|SUT_|OBS_|LOADGEN_|TRACE_|OTEL_|TARGET|API=)' | sort > "$out/bench-env.txt"
  local start; start=$(date +%s.%N)
  pin dotnet "$TOOL" run --out "$out" "$@" 2>&1 | tee "$out/console.log"
  local rc=${PIPESTATUS[0]}
  local end; end=$(date +%s.%N)
  python3 scripts/bench/collect.py --start "$start" --end "$end" --out "$out" 2>&1 | tee -a "$out/console.log"
  echo "$rc" > "$out/exit-code.txt"
  return 0
}
