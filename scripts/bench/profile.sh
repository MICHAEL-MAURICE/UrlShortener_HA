#!/usr/bin/env bash
# CPU/lock profile of one redirect replica under open-loop load (dotnet-trace attached through the container's
# diagnostic socket). Usage: scripts/bench/profile.sh OUT_DIR [RATE=5000] [URL=$ORIGIN_URL] [extra load args...]
# Needs: dotnet-trace (dotnet tool install -g dotnet-trace). Output: load/ (load-tool results), redirect.nettrace,
# redirect.speedscope.json, locks.txt (Monitor wait attribution), top-exclusive.txt.
source "$(dirname "$0")/lib.sh"
OUT=$1; RATE=${2:-5000}; URL=${3:-$ORIGIN_URL}; shift 3 2>/dev/null || shift $#
TRACE=${DOTNET_TRACE:-$HOME/.dotnet/tools/dotnet-trace}
mkdir -p "$OUT"; write_env "$OUT"
C=$(dc ps -q redirect | head -1); HP=$(docker inspect "$C" --format '{{.State.Pid}}')
S=$(ls "/proc/$HP/root/tmp/" | grep dotnet-diagnostic | head -1)
(pin dotnet "$TOOL" run --out "$OUT/load" --scenario "profile-$(basename "$OUT")" --target "$URL" \
   --dataset "${DATASET:-$ROOT/results/datasets/z-50000.txt}" --mix mixed --rate "$RATE" --duration 40s --warmup 5s "$@" \
   > "$OUT/load-console.log" 2>&1 &)
sleep 12
timeout 90 "$TRACE" collect --diagnostic-port "/proc/$HP/root/tmp/$S,connect" --duration 00:00:00:15 -o "$OUT/redirect.nettrace" > "$OUT/trace.log" 2>&1
until [ -f "$OUT/load/summary.json" ]; do sleep 2; done
"$TRACE" convert --format Speedscope "$OUT/redirect.nettrace" -o "$OUT/redirect" > /dev/null 2>&1 || true
[ -f "$OUT/redirect.speedscope.json" ] && python3 "$(dirname "$0")/profile_analysis.py" "$OUT/redirect.speedscope.json" "$OUT"
python3 - "$OUT/load/summary.json" <<'PY'
import json,sys; s=json.load(open(sys.argv[1])); l=s['read_latency_ms']
print(f"offered={s['offered_rps']} achieved={s['achieved_rps']} errors={s['error_rate']:.2%} timeouts={s['timeout_rate']:.2%} p95={l['p95']} p99={l['p99']}")
PY
