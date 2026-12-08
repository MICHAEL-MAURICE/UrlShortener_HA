#!/usr/bin/env bash
# Shared helpers for benchmark/verification scripts.
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
# Content fingerprint of the code under test (the repository may have no git commits).
source_fingerprint() {
  (cd "$ROOT" && find src tests tools Dockerfile docker-compose.yml Directory.Packages.props deploy/compose deploy/monitoring \
     -type f -not -path '*/bin/*' -not -path '*/obj/*' 2>/dev/null | LC_ALL=C sort | xargs sha256sum | sha256sum | cut -c1-16)
}
git_commit() { git -C "$ROOT" rev-parse --short HEAD 2>/dev/null || echo "none"; }
run_id() { echo "$(date -u +%Y%m%dT%H%M%SZ)-$1"; }
# Records the environment next to every result set.
write_env() {
  local out="$1"; mkdir -p "$out"
  {
    echo "timestamp_utc=$(date -u +%FT%TZ)"
    echo "source_fingerprint=$(source_fingerprint)"
    echo "git_commit=$(git_commit)"
    echo "kernel=$(uname -r)"
    echo "cpu_model=$(grep -m1 'model name' /proc/cpuinfo | cut -d: -f2 | xargs)"
    echo "vcpus=$(nproc)"
    echo "mem_total_kb=$(grep MemTotal /proc/meminfo | awk '{print $2}')"
    echo "docker=$(docker version --format '{{.Server.Version}}' 2>/dev/null)"
    echo "compose=$(docker compose version --short 2>/dev/null)"
    echo "dotnet_sdk=$(dotnet --version 2>/dev/null)"
    echo "machines_used=1 (single VM; all containers share it)"
  } > "$out/environment.txt"
  docker images --format '{{.Repository}}:{{.Tag}} {{.ID}} {{.CreatedAt}}' | grep -E 'urlshortener/' > "$out/images.txt" 2>/dev/null || true
}
