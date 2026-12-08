#!/usr/bin/env bash
# Redirect-host runtime settings vs CPU cost: one replica (cores 1-2, infrastructure on core 0), origin path,
# read-only Zipf 50k, open loop at ~idle (10 rps), 2,000 and 5,000 rps, for each variant:
#   default        .NET defaults as shipped (Server GC + DATAS, thread-pool spin limit 70)
#   nospin         DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0 (worker threads block instead of spinning)
#   workstation    DOTNET_gcServer=0 (workstation GC, concurrent)
# Output: runtime.csv (variant, rate, redirect CPU cores, CPU µs per request, p50/p95/p99, memory).
# Usage: scripts/bench/runtime_tuning.sh ["default nospin workstation"] ["10 2000 5000"]
source "$(dirname "$0")/lib.sh"
VARIANTS=${1:-"default nospin workstation"}; RATES=${2:-"10 2000 5000"}
OUT=${OUT:-$OUT_ROOT/profiling/$(date -u +%Y%m%dT%H%M%SZ)-runtime-tuning}
export SUT_CPUSET=0 REDIRECT_CPUSET=1-2 OBS_CPUSET=3 LOADGEN_CPUSET=3 REDIRECT_REPLICAS=1 REDIRECT_CPUS=0 TRACE_SAMPLE_RATIO=0.01
mkdir -p "$OUT"; bench_build_tool
DATASET=$(seed_dataset z 50000)
echo "variant,rate,achieved_rps,redirect_cpu_cores,cpu_us_per_request,p50_ms,p95_ms,p99_ms,redirect_mem_mb,gc_collections_s" > "$OUT/runtime.csv"
for v in $VARIANTS; do
  unset DOTNET_TP_SPIN_LIMIT DOTNET_GC_SERVER
  case $v in nospin) export DOTNET_TP_SPIN_LIMIT=0 ;; workstation) export DOTNET_GC_SERVER=0 ;; esac
  stack_up; dc stop worker >/dev/null 2>&1
  pin dotnet "$TOOL" run --out "$OUT/$v/warm" --scenario warm --target "$ORIGIN_URL" --dataset "$DATASET" --mix read-only \
      --rate 2000 --duration 10s --warmup 0 --prewarm 1 --max-p95-ms 100000 --max-p99-ms 100000 >/dev/null 2>&1
  for r in $RATES; do
    run_load "$OUT/$v/rate-$r" --scenario "runtime-$v-$r" --target "$ORIGIN_URL" --dataset "$DATASET" --rate "$r" --duration 30s \
      --warmup 5s --mix read-only --distribution zipf --metrics "$(metrics_urls)" --max-p95-ms 100000 --max-p99-ms 100000 >/dev/null
    python3 - "$OUT/$v/rate-$r" "$v" "$r" >> "$OUT/runtime.csv" <<'PY'
import csv, io, json, subprocess, sys
d, v, r = sys.argv[1:]
row = next(csv.DictReader(io.StringIO(subprocess.run(["python3", "scripts/bench/summarize.py", d], capture_output=True, text=True).stdout)))
gc = [float(x["value"]) for x in csv.DictReader(open(f"{d}/resources.csv")) if x["metric"] == "gc_collections_s_by_job" and "redirect" in x["label"]]
cpu = float(row["cpu_redirect"] or 0); rps = float(row["achieved_rps"])
print(f'{v},{r},{rps},{cpu},{cpu / max(rps, 1) * 1e6:.0f},{row["p50"]},{row["p95"]},{row["p99"]},{row["mem_redirect_mb"]},{sum(gc) / max(len(gc), 1):.2f}')
PY
    tail -1 "$OUT/runtime.csv"
  done
done
unset DOTNET_TP_SPIN_LIMIT DOTNET_GC_SERVER; dc start worker >/dev/null 2>&1
python3 scripts/bench/table.py < "$OUT/runtime.csv"
