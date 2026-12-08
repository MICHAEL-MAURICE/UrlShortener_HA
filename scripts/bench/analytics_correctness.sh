#!/usr/bin/env bash
# Analytics exactly-once-effect check under failures (isolated; local stack only):
#   1. stop workers, produce N synthetic events (deterministic ids, tag T);
#   2. start W workers and SIGKILL them mid-drain (twice, at ~25 % and ~60 % persisted) — uncommitted offsets are
#      redelivered, so some batches are processed twice;
#   3. after the drain, verify raw rows = N, hourly sum = N, every dimension sum = N, per-code hourly = per-code raw;
#   4. REPLAY: produce the same N events again (same ids, codes, visitors) and drain;
#   5. verify the same totals and that the HyperLogLog sketches are byte-identical to before the replay.
# Usage: scripts/bench/analytics_correctness.sh [N=200000] [CODES=5000] [W=2]
source "$(dirname "$0")/lib.sh"
N=${1:-200000}; CODES=${2:-5000}; W=${3:-2}
OUT=${OUT:-$OUT_ROOT/analytics/$(date -u +%Y%m%dT%H%M%SZ)-correctness}
mkdir -p "$OUT"; write_env "$OUT"; bench_build_tool
rpk() { dc exec -T redpanda rpk "$@"; }
psql_q() { dc exec -T postgres psql -U app -d urlshortener -At -c "$1"; }
T="ac$(date +%H%M%S)"
rows() { psql_q "select count(*) from raw_clicks where event_id like '$T-%'"; }
wait_group_empty() { for _ in $(seq 1 60); do st=$(rpk group describe analytics-aggregator 2>/dev/null | awk '/^STATE/{print $2}'); [ "$st" == "Empty" ] || [ "$st" == "Dead" ] && return; sleep 1; done; }
drain() { # wait until lag is 0 and the group is stable, for up to 900 s
  local s=$SECONDS
  while [ $((SECONDS - s)) -lt 900 ]; do
    lag=$(rpk group describe analytics-aggregator 2>/dev/null | awk '/^TOTAL-LAG/{print $2}')
    st=$(rpk group describe analytics-aggregator 2>/dev/null | awk '/^STATE/{print $2}')
    [ "$st" == "Stable" ] && [ "${lag:-1}" == "0" ] && return 0; sleep 2
  done; echo "TIMEOUT" | tee -a "$OUT/log.txt"; return 1
}
checks() { # $1 = label
  psql_q "select '$1',
    (select count(*) from raw_clicks where event_id like '$T-%'),
    (select coalesce(sum(clicks),0) from click_hourly where short_code like '$T-c%'),
    (select coalesce(sum(clicks),0) from click_daily_dim where short_code like '$T-c%' and dim='country'),
    (select coalesce(sum(clicks),0) from click_daily_dim where short_code like '$T-c%' and dim='device'),
    (select coalesce(sum(clicks),0) from click_daily_dim where short_code like '$T-c%' and dim='referrer'),
    (select count(*) from (select r.short_code from raw_clicks r where r.event_id like '$T-%' group by r.short_code
        having count(*) <> (select sum(h.clicks) from click_hourly h where h.short_code = r.short_code)) x),
    (select md5(string_agg(encode(sketch,'hex'), ',' order by short_code, day)) from click_daily_unique where short_code like '$T-c%')"
}
echo "label,raw_rows,hourly_sum,country_sum,device_sum,referrer_sum,codes_with_mismatch,sketch_md5" > "$OUT/checks.csv"
dc stop worker >/dev/null 2>&1; wait_group_empty
pin dotnet "$TOOL" produce --count "$N" --codes "$CODES" --tag "$T" --out "$OUT/produce-1.json" > "$OUT/produce-1.log"
WORKER_REPLICAS=$W dc up -d --no-deps --scale worker=$W worker >/dev/null 2>&1
for frac in 25 60; do
  until [ "$(rows)" -ge $((N * frac / 100)) ]; do sleep 0.5; done
  echo "$(date -u +%T) persisted=$(rows) → SIGKILL all workers" | tee -a "$OUT/log.txt"
  for c in $(dc ps -q worker); do docker kill -s KILL "$c" >/dev/null; done
  sleep 2; WORKER_REPLICAS=$W dc up -d --no-deps --scale worker=$W worker >/dev/null 2>&1
done
drain; sleep 3; checks after-kills | tr '|' ',' | tee -a "$OUT/checks.csv"
dc stop worker >/dev/null 2>&1; wait_group_empty
pin dotnet "$TOOL" produce --count "$N" --codes "$CODES" --tag "$T" --out "$OUT/produce-2-replay.json" > "$OUT/produce-2.log"
WORKER_REPLICAS=$W dc up -d --no-deps --scale worker=$W worker >/dev/null 2>&1
drain; sleep 3; checks after-replay | tr '|' ',' | tee -a "$OUT/checks.csv"
python3 - "$OUT/checks.csv" "$N" <<'PY' | tee "$OUT/verdict.txt"
import csv, sys
rows = list(csv.DictReader(open(sys.argv[1]))); n = int(sys.argv[2]); ok = True
for r in rows:
    for k in ("raw_rows", "hourly_sum", "country_sum", "device_sum", "referrer_sum"):
        if int(r[k]) != n: ok = False; print(f"FAIL {r['label']}: {k}={r[k]} expected {n}")
    if int(r["codes_with_mismatch"]) != 0: ok = False; print(f"FAIL {r['label']}: {r['codes_with_mismatch']} codes with hourly != raw")
if len(rows) == 2 and rows[0]["sketch_md5"] != rows[1]["sketch_md5"]: ok = False; print("FAIL: HLL sketches changed after replay")
print("PASS: exact counts after 2 SIGKILL rounds and a full duplicate replay; sketches unchanged" if ok else "FAIL")
PY
