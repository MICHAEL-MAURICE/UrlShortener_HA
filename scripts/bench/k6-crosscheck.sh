#!/usr/bin/env bash
# Cross-checks the custom generator against k6 at the same open-loop rates (both pinned to LOADGEN_CPUSET).
# Usage: scripts/bench/k6-crosscheck.sh TARGET_URL DATASET "2000 5000 8000" [DURATION]
source "$(dirname "$0")/lib.sh"
URL=$1; DATASET=$2; RATES=${3:-"2000 5000"}; DUR=${4:-30s}
OUT=${OUT:-$OUT_ROOT/calibration/$(date -u +%Y%m%dT%H%M%SZ)-k6-crosscheck}
mkdir -p "$OUT"; write_env "$OUT"
echo "tool,rate,achieved_rps,p50_ms,p90_ms,p95_ms,p99_ms,max_ms,errors,dropped" > "$OUT/crosscheck.csv"
for r in $RATES; do
  wait_lag_zero
  docker run --rm --user "$(id -u):$(id -g)" --network host --cpuset-cpus "${LOADGEN_CPUSET:-3}" -v "$ROOT:/w" -w /w grafana/k6:0.57.0 run --quiet \
    -e TARGET="$URL" -e DATASET="/w/${DATASET#$ROOT/}" -e RATE="$r" -e DURATION="$DUR" -e PREALLOCATED_VUS=$((r / 10 + 50)) \
    --summary-export "$OUT/k6-$r.json" tools/k6/redirect.js > "$OUT/k6-$r.log" 2>&1
  python3 - "$OUT/k6-$r.json" "$r" "${DUR%s}" >> "$OUT/crosscheck.csv" <<'PY'
import json, sys
s = json.load(open(sys.argv[1]))["metrics"]; r = sys.argv[2]; d = float(sys.argv[3])
t = s.get("http_req_duration{kind:read}", s["http_req_duration"])
fails = s.get("http_req_failed", {}).get("passes", 0)
print(f"k6,{r},{s['http_reqs']['count']/d:.0f},{t['med']:.3f},{t['p(90)']:.3f},{t['p(95)']:.3f},{t['p(99)']:.3f},{t['max']:.3f},{fails},{s.get('dropped_iterations',{}).get('count',0)}")
PY
  wait_lag_zero
  run_load "$OUT/dotnet-$r" --scenario "crosscheck-$r" --target "$URL" --dataset "$DATASET" --mix read-only --distribution uniform --rate "$r" --duration "$DUR" --warmup 5s >/dev/null
  python3 - "$OUT/dotnet-$r/summary.json" "$r" >> "$OUT/crosscheck.csv" <<'PY'
import json, sys
s = json.load(open(sys.argv[1])); l = s["read_latency_ms"]
print(f"dotnet,{sys.argv[2]},{s['achieved_rps']:.0f},{l['p50']},{l['p90']},{l['p95']},{l['p99']},{l['max']},{int(s['error_rate']*s['completed'])},{s['dropped']}")
PY
done
python3 scripts/bench/table.py < "$OUT/crosscheck.csv"
