#!/usr/bin/env bash
# Validates prerequisites for running the stack and the benchmarks. Exit code 1 if something required is missing.
ok=1
need() { if command -v "$1" >/dev/null 2>&1; then printf '  ✔ %-10s %s\n' "$1" "$($2 2>&1 | head -1)"; else printf '  ✘ %-10s missing (%s)\n' "$1" "$3"; [ "$4" == req ] && ok=0; fi; }
echo "Tools:"
need docker "docker version --format {{.Server.Version}}" "Docker Engine 24+" req
need dotnet "dotnet --version" ".NET 10 SDK — build, tests, load generator" req
need curl "curl --version" "smoke test" req
need python3 "python3 --version" "smoke test, metrics collection, reports" req
need taskset "taskset --version" "CPU pinning of the load generator (util-linux); optional" opt
python3 -c "import matplotlib" 2>/dev/null && echo "  ✔ matplotlib (charts)" || echo "  ✘ matplotlib missing: pip install matplotlib (only for scripts/bench/report.py)"
docker compose version >/dev/null 2>&1 && echo "  ✔ docker compose $(docker compose version --short)" || { echo "  ✘ docker compose v2 missing"; ok=0; }
echo "Resources:"
cpus=$(nproc); mem=$(awk '/MemTotal/ {printf "%.1f", $2/1048576}' /proc/meminfo); disk=$(df -Pk . | awk 'NR==2 {printf "%.0f", $4/1048576}')
echo "  CPUs: $cpus   RAM: ${mem} GiB   free disk: ${disk} GiB   open files limit: $(ulimit -n)"
[ "$cpus" -lt 2 ] && echo "  ! fewer than 2 CPUs: use deploy/compose/laptop.yml and scripts/bench/run.sh laptop"
awk "BEGIN{exit !($mem < 6)}" && echo "  ! less than 6 GiB RAM: use deploy/compose/laptop.yml (full stack + monitoring needs ~6 GiB)"
[ "$(ulimit -n)" -lt 4096 ] && echo "  ! open-files limit < 4096 limits load-generator connections (ulimit -n 65536)"
echo "Ports (must be free): 8080 8081 8090 8404 3000 9090 18888 5432 6379 8000 19092"
for p in 8080 8081 8090 8404 3000 9090 18888 5432 6379 8000 19092; do
  (exec 3<>/dev/tcp/127.0.0.1/$p) 2>/dev/null && echo "  ! port $p already in use (fine if it is this stack)"
done
[ $ok == 1 ] && echo "prerequisites OK" || { echo "prerequisites missing"; exit 1; }
