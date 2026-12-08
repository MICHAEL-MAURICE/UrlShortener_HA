#!/usr/bin/env bash
# Redirect-tier horizontal scaling. For each replica count N, step the open-loop rate until two consecutive steps
# fail; "max sustainable" = highest passing step. Workload: origin via HAProxy (no edge cache), warm caches,
# Zipf(1.0) over a seeded dataset. The analytics worker is STOPPED during the runs (isolated experiment: clicks are
# still produced to Kafka and drained afterwards) so that the redirect tier — not PostgreSQL — is the bottleneck.
# Usage:
#   scripts/bench/scaling.sh fixed     "1 2 4 8"   # N replicas share REDIRECT_CPUSET (default cores 1-2), no quota
#   scripts/bench/scaling.sh expansion "1 2 4 8"   # each replica gets REDIRECT_CPUS (default 0.25) on REDIRECT_CPUSET
# Env: RATES, DATASET_SIZE (50000), STEP_DURATION (20s), MAX_P95_MS (50), MAX_P99_MS (250)
source "$(dirname "$0")/lib.sh"
KIND=${1:-fixed}; COUNTS=${2:-"1 2 4 8"}
OUT=${OUT:-$OUT_ROOT/scaling/$(date -u +%Y%m%dT%H%M%SZ)-redirect-$KIND}
export SUT_CPUSET=${SUT_CPUSET:-0} REDIRECT_CPUSET=${REDIRECT_CPUSET:-1-2} OBS_CPUSET=${OBS_CPUSET:-3} LOADGEN_CPUSET=${LOADGEN_CPUSET:-3}
[ "$KIND" == "expansion" ] && export REDIRECT_CPUS=${REDIRECT_CPUS:-0.25} || export REDIRECT_CPUS=0
export TRACE_SAMPLE_RATIO=${TRACE_SAMPLE_RATIO:-0.01}
RATES_DEFAULT="500 1000 2000 3000 4000 5000 6000 8000 10000 12000 14000 16000 18000 20000 22000 25000"
mkdir -p "$OUT"; bench_build_tool
echo "replicas,cpus_total,max_sustainable_rps,p95_at_max,p99_at_max,redirect_cpu_at_max,lb_cpu_at_max" > "$OUT/scaling.csv"
for n in $COUNTS; do
  export REDIRECT_REPLICAS=$n
  stack_up
  dc stop worker >/dev/null 2>&1
  DATASET=$(seed_dataset z ${DATASET_SIZE:-50000})
  # warm L1/Redis on every replica
  pin dotnet "$TOOL" run --out "$OUT/n$n/warm" --scenario warm --target "$ORIGIN_URL" --dataset "$DATASET" --mix read-only \
      --rate 2000 --duration 10s --warmup 0 --prewarm 1 --max-p95-ms 100000 --max-p99-ms 100000 >/dev/null 2>&1
  OUT="$OUT/n$n" STOP_AFTER_FAILS=2 STEP_DURATION=${STEP_DURATION:-20s} MAX_P95_MS=${MAX_P95_MS:-50} MAX_P99_MS=${MAX_P99_MS:-250} \
    ./scripts/bench/stress.sh "scale-$KIND-n$n" "$ORIGIN_URL" "$DATASET" "${RATES:-$RATES_DEFAULT}" --mix read-only --distribution zipf \
    | grep -E "===|offered|verdict|cpu cores"
  python3 - "$OUT/n$n" "$n" "$REDIRECT_CPUS" "$REDIRECT_CPUSET" >> "$OUT/scaling.csv" <<'PY'
import csv, io, subprocess, sys
d, n, quota, cpuset = sys.argv[1:]
rows = list(csv.DictReader(io.StringIO(subprocess.run(["python3", "scripts/bench/summarize.py", d], capture_output=True, text=True).stdout)))
ok = [r for r in rows if r["pass"] == "True" and r["scenario"].startswith("scale-")]
best = max(ok, key=lambda r: float(r["offered_rps"])) if ok else None
cores = len(range(int(cpuset.split("-")[0]), int(cpuset.split("-")[-1]) + 1))
total = min(float(quota) * int(n), cores) if float(quota) > 0 else cores
print(f'{n},{total},{best["offered_rps"] if best else 0},{best["p95"] if best else ""},{best["p99"] if best else ""},{best["cpu_redirect"] if best else ""},{best["cpu_lb"] if best else ""}')
PY
  tail -1 "$OUT/scaling.csv"
done
dc start worker >/dev/null 2>&1
python3 scripts/bench/table.py < "$OUT/scaling.csv"
