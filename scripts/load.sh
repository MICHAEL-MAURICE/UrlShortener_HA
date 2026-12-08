#!/usr/bin/env bash
# Reproducible load runs against the local compose stack. Writes JSON results under results/.
#   ./scripts/load.sh            edge target (CDN emulator → origin), mixed + viral, cold + warm
#   ./scripts/load.sh origin     origin target (no edge cache) — exercises L1/Redis/DynamoDB directly
set -euo pipefail
cd "$(dirname "$0")/.."
TARGET=${1:-edge}
DURATION=${DURATION:-20}
CONCURRENCY=${CONCURRENCY:-64}
LINKS=${LINKS:-2000}
URL=http://localhost:8080
[ "$TARGET" == "origin" ] && URL=http://localhost:8081
dotnet run -c Release --project tools/UrlShortener.LoadTest -- \
  --target "$URL" --api http://localhost:8080 --scenario all --cache both \
  --duration "$DURATION" --concurrency "$CONCURRENCY" --links "$LINKS" \
  --out "results/load-$TARGET.json"
