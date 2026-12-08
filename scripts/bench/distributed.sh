#!/usr/bin/env bash
# Distributed load generation: K generator processes share one open-loop rate (each sends RATE/K and uses its own
# seed), then their histograms are merged exactly (bucket-wise) by `UrlShortener.LoadTest merge`.
# Modes:
#   local  GENERATOR_CPUSETS="2 3"                 — K processes on this machine, each pinned to its own cpuset
#   ssh    GENERATOR_HOSTS="lg1 lg2"               — K remote Linux hosts (need .NET 10 runtime + the published tool
#                                                     at $REMOTE_DIR; results copied back with scp). NOT exercised in
#                                                     the benchmark environment (only one machine was available).
# Usage: scripts/bench/distributed.sh RATE DURATION TARGET DATASET [extra run args]
source "$(dirname "$0")/lib.sh"
RATE=$1; DUR=$2; URL=$3; DATASET=$4; shift 4
OUT=${OUT:-$OUT_ROOT/distributed/$(date -u +%Y%m%dT%H%M%SZ)-$RATE}
mkdir -p "$OUT"; write_env "$OUT"
start=$(date +%s.%N); pids=(); dirs=()
if [ -n "${GENERATOR_HOSTS:-}" ]; then
  hosts=($GENERATOR_HOSTS); K=${#hosts[@]}; REMOTE_DIR=${REMOTE_DIR:-/opt/urlshortener-loadtest}
  for i in "${!hosts[@]}"; do
    d="$OUT/gen-$i"; dirs+=("$d"); mkdir -p "$d"
    ssh "${hosts[$i]}" "cd $REMOTE_DIR && dotnet UrlShortener.LoadTest.dll run --out /tmp/lg-$i --target $URL --dataset $(basename "$DATASET") \
        --rate $RATE --duration $DUR --generator-index $i --generator-count $K $*" > "$d/console.log" 2>&1 &
    pids+=($!)
  done
  wait "${pids[@]}"
  for i in "${!hosts[@]}"; do scp -q "${hosts[$i]}:/tmp/lg-$i/*" "$OUT/gen-$i/"; done
else
  cpusets=(${GENERATOR_CPUSETS:-"2 3"}); K=${#cpusets[@]}
  for i in "${!cpusets[@]}"; do
    d="$OUT/gen-$i"; dirs+=("$d")
    LOADGEN_CPUSET=${cpusets[$i]} pin dotnet "$TOOL" run --out "$d" --scenario "dist-$i-of-$K" --target "$URL" --dataset "$DATASET" \
      --rate "$RATE" --duration "$DUR" --generator-index "$i" --generator-count "$K" --run-id "dist-$(basename "$OUT")-g$i" "$@" > "$d.console.log" 2>&1 &
    pids+=($!)
  done
  wait "${pids[@]}"
fi
end=$(date +%s.%N)
dotnet "$TOOL" merge --inputs "$(IFS=,; echo "${dirs[*]}")" --out "$OUT/merged" | tee "$OUT/merged.console.log"
python3 scripts/bench/collect.py --start "$start" --end "$end" --out "$OUT/merged" | tail -2
