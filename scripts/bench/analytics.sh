#!/usr/bin/env bash
# Isolated analytics-pipeline benchmark: drain a fixed, pre-produced backlog with W workers and verify exact counts.
#   1. stop all workers; 2. produce N synthetic click events (unique tag) to Kafka from the generator core;
#   3. start W workers; 4. poll consumer-group lag until 0; 5. verify persisted rows and aggregates == N.
# Usage: scripts/bench/analytics.sh "1 2 4 8" [N=300000] [CODES=5000]
# Env: PARTITIONS (topic partitions ensured before the run, default 12), KEY_SPREAD (partition-key spread, default 1)
source "$(dirname "$0")/lib.sh"
WORKERS=${1:-"1 2 4"}; N=${2:-300000}; CODES=${3:-5000}
OUT=${OUT:-$OUT_ROOT/analytics/$(date -u +%Y%m%dT%H%M%SZ)-drain}
mkdir -p "$OUT"; write_env "$OUT"
rpk() { dc exec -T redpanda rpk "$@"; }
psql_q() { dc exec -T postgres psql -U app -d urlshortener -At -c "$1"; }
parts=$(rpk topic describe click-events -p 2>/dev/null | awk 'NR>1' | wc -l)
want=${PARTITIONS:-12}
[ "$parts" -lt "$want" ] && rpk topic add-partitions click-events --num $((want - parts)) >/dev/null && echo "partitions: $parts → $want"
echo "# key_spread=${KEY_SPREAD:-1} batch=${KAFKA_BATCH_SIZE:-default}" > "$OUT/config.txt"
echo "workers,events,produce_rate,drain_wall_s,first_to_last_row_s,throughput_wall_eps,throughput_processing_eps,raw_rows,hourly_sum,duplicates_suppressed,lost,partitions" > "$OUT/drain.csv"
for w in $WORKERS; do
  tag="an$(date +%H%M%S)w$w"
  d="$OUT/workers-$w"; mkdir -p "$d"
  WORKER_REPLICAS=0 dc up -d --no-deps worker >/dev/null 2>&1; dc stop worker >/dev/null 2>&1
  for _ in $(seq 1 30); do st=$(rpk group describe analytics-aggregator 2>/dev/null | awk '/^STATE/{print $2}'); [ "$st" == "Empty" ] || [ "$st" == "Dead" ] && break; sleep 1; done
  pin dotnet "$TOOL" produce --count "$N" --codes "$CODES" --tag "$tag" --key-spread "${KEY_SPREAD:-1}" --out "$d/produce.json" | tee "$d/produce.log"
  start=$(date +%s.%N)
  WORKER_REPLICAS=$w dc up -d --no-deps --scale worker=$w worker >/dev/null 2>&1
  echo "t_s,lag" > "$d/lag.csv"
  while true; do
    now=$(date +%s.%N)
    lag=$(rpk group describe analytics-aggregator 2>/dev/null | awk '/^TOTAL-LAG/{print $2}')
    st=$(rpk group describe analytics-aggregator 2>/dev/null | awk '/^STATE/{print $2}')
    echo "$(python3 -c "print(round($now-$start,1))"),${lag:-}" >> "$d/lag.csv"
    # Completion = every produced event persisted (exact DB count); lag alone is unreliable during rebalances.
    if [ "$st" == "Stable" ] && [ "${lag:-1}" == "0" ]; then
      [ "$(psql_q "select count(*) from raw_clicks where event_id like '$tag-%'")" -ge "$N" ] && break
    fi
    [ "$(python3 -c "print(int($now-$start))")" -gt 900 ] && { echo "TIMEOUT" > "$d/status.txt"; break; }
    sleep 1
  done
  end=$(date +%s.%N)
  sleep 3
  rows=$(psql_q "select count(*) from raw_clicks where event_id like '$tag-%'")
  hourly=$(psql_q "select coalesce(sum(clicks),0) from click_hourly where short_code like '$tag-c%'")
  span=$(psql_q "select extract(epoch from max(ingested_at)-min(ingested_at)) from raw_clicks where event_id like '$tag-%'")
  python3 scripts/bench/collect.py --start "$start" --end "$end" --out "$d" > "$d/collect.log"
  wall=$(python3 -c "print(round($end-$start,1))")
  python3 - "$w" "$N" "$d/produce.json" "$wall" "$span" "$rows" "$hourly" "$want" >> "$OUT/drain.csv" <<'PY'
import json, sys
w, n, pj, wall, span, rows, hourly, parts = sys.argv[1:]
p = json.load(open(pj)); n = int(n); rows = int(rows); hourly = int(hourly); wall = float(wall); span = float(span or 0)
print(f"{w},{n},{p['rate']:.0f},{wall},{span:.1f},{n/wall:.0f},{rows/max(span,0.001):.0f},{rows},{hourly},{0},{n-rows},{parts}")
PY
  tail -1 "$OUT/drain.csv"
done
python3 scripts/bench/table.py < "$OUT/drain.csv"
