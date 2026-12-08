#!/usr/bin/env bash
# Full local verification: restore → build → unit tests → fresh compose stack → integration tests → smoke.
# Logs go to $OUT/. Set COMPOSE_FILES to add overrides (e.g. the proxy build override).
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/lib/common.sh
OUT=${OUT:-results/verification/$(date -u +%Y%m%dT%H%M%SZ)}
mkdir -p "$OUT"
write_env "$OUT"
COMPOSE=${COMPOSE_FILES:-"-f docker-compose.yml"}
step() { printf '\n\033[1m== %s\033[0m\n' "$*"; }

step "dotnet restore";            dotnet restore 2>&1 | tail -3 | tee $OUT/restore.log
step "dotnet build (Release)";    dotnet build -c Release --no-restore 2>&1 | tail -4 | tee $OUT/build.log
step "unit tests";                dotnet test tests/UrlShortener.UnitTests -c Release --no-build --logger "trx;LogFileName=unit.trx" --results-directory "$OUT" 2>&1 | tail -2 | tee $OUT/unit-tests.log
step "edge-log-bridge mapping";   python3 -I deploy/aws/edge-log-bridge/test_handler.py | tee $OUT/bridge-test.log
step "build images";              docker compose $COMPOSE build 2>&1 | tail -6 | tee $OUT/docker-build.log
step "fresh stack (down -v, up)"; docker compose down -v --remove-orphans >/dev/null 2>&1 || true
                                  docker compose up -d --wait --wait-timeout 300 2>&1 | tail -12 | tee $OUT/compose-up.log
                                  docker compose ps --format 'table {{.Service}}\t{{.Status}}' | tee -a $OUT/compose-up.log
                                  docker compose logs init 2>&1 | grep -E "init\[0\]|complete" | sed 's/^.*init\[0\] //' | tee $OUT/init.log
step "init is repeatable";        docker compose run --rm init 2>&1 | grep -E "init\[0\]" | sed 's/^.*init\[0\] //' | tee -a $OUT/init.log
step "integration tests";         dotnet test tests/UrlShortener.IntegrationTests -c Release --no-build --logger "trx;LogFileName=integration.trx" --results-directory "$OUT" 2>&1 | tail -2 | tee $OUT/integration-tests.log
step "smoke test";                ./scripts/smoke.sh 2>&1 | sed 's/\x1b\[[0-9;]*m//g' | tee $OUT/smoke.log | tail -1
step "image sizes";               docker images --format '{{.Repository}}:{{.Tag}} {{.Size}}' | grep urlshortener | tee $OUT/images.log
