#!/usr/bin/env bash
# Stops the stack and removes benchmark data. Keeps results/ (evidence). Use --all to also remove images.
cd "$(dirname "$0")/../.."
docker compose -f docker-compose.yml -f deploy/compose/bench.yml --profile monitoring down -v --remove-orphans
rm -rf results/datasets
[ "${1:-}" == "--all" ] && docker image rm urlshortener/redirect:local urlshortener/api:local urlshortener/worker:local urlshortener/edge:local urlshortener/init:local 2>/dev/null
echo "stack stopped; volumes and generated datasets removed (results/ kept)"
