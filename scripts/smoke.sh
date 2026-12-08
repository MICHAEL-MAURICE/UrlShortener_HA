#!/usr/bin/env bash
# End-to-end smoke test against the docker compose stack (docker compose up -d --build first).
# Requires: bash, curl, python3, docker compose. Exercises the public path through the edge emulator.
# Usage: ./scripts/smoke.sh [--skip-replay] [--skip-outage]
set -uo pipefail
EDGE=${EDGE:-http://localhost:8080}
ORIGIN=${ORIGIN:-http://localhost:8081}
API=${API:-$EDGE}
SKIP_REPLAY=0; SKIP_OUTAGE=0
for a in "$@"; do case $a in --skip-replay) SKIP_REPLAY=1;; --skip-outage) SKIP_OUTAGE=1;; esac; done
PASS=0; FAIL=0; RUN=$(date +%s)
c() { curl -s --noproxy '*' --max-time 10 "$@"; }
ok() { PASS=$((PASS+1)); printf '  \033[32mPASS\033[0m %s\n' "$1"; }
bad() { FAIL=$((FAIL+1)); printf '  \033[31mFAIL\033[0m %s\n' "$1"; }
check() { if [ "$2" == "$3" ]; then ok "$1 ($3)"; else bad "$1: expected '$2' got '$3'"; fi; }
json() { python3 -c "import sys,json; d=json.load(sys.stdin); print(eval('d'+sys.argv[1]))" "$1"; }
bucket() { python3 -c "import sys,json; d=json.load(sys.stdin); print(next((b['clicks'] for b in d[sys.argv[1]] if b['key']==sys.argv[2]), 0))" "$1" "$2"; }
status() { c -o /dev/null -w '%{http_code}' "$@"; }
header() { c -o /dev/null -D - "${@:2}" | tr -d '\r' | awk -v h="$1" 'BEGIN{IGNORECASE=1} tolower($0) ~ "^"tolower(h)":" {sub(/^[^:]*: */,""); print}'; }
create() { c -X POST "$API/api/v1/shorten" -H 'content-type: application/json' "$@"; }
stats() { c "$API/api/v1/stats/$1" -H "authorization: Bearer ${2:-dev-key-alice}"; }
wait_total() { # code expected timeout
  for _ in $(seq 1 "$3"); do t=$(stats "$1" | json "['total_clicks']" 2>/dev/null); [ "$t" == "$2" ] && { echo "$t"; return; }; sleep 1; done; echo "${t:-?}"; }

echo "== 1. Health"
for p in "$EDGE/_edge/health" "$ORIGIN/healthz/ready" "http://localhost:8090/healthz/ready"; do check "GET $p" 200 "$(status "$p")"; done
for s in redirect api worker edge; do
  h=$(docker compose ps --format '{{.Service}} {{.Health}}' | awk -v s=$s '$1==s{print $2}' | sort -u | tr '\n' ' ')
  check "container $s healthy" "healthy " "$h"
done

echo "== 2. Create (anonymous, registered alias, premium) — 201 with UTC timestamps"
R=$(create -d '{"long_url":"https://example.com/smoke?x=1"}'); ANON=$(echo "$R" | json "['short_code']")
check "anonymous code is 7 chars" 7 "${#ANON}"
check "created_at is UTC" Z "$(echo "$R" | json "['created_at'][-1]")"
ALIAS="Smoke-$RUN"
R=$(create -H 'authorization: Bearer dev-key-alice' -d "{\"long_url\":\"https://example.org/launch\",\"custom_alias\":\"$ALIAS\",\"expires_in_seconds\":3600}")
check "alias created" "$ALIAS" "$(echo "$R" | json "['short_code']")"
DUP1=$(create -H 'authorization: Bearer dev-key-premium' -d '{"long_url":"https://example.com/same"}' | json "['short_code']")
DUP2=$(create -H 'authorization: Bearer dev-key-premium' -d '{"long_url":"https://example.com/same"}' | json "['short_code']")
[ "$DUP1" != "$DUP2" ] && ok "duplicate destination → distinct codes ($DUP1, $DUP2)" || bad "duplicate destination reused a code"
LC=$(echo "$ALIAS" | tr 'A-Z' 'a-z')
check "case-sensitive: lower-cased alias is a different (missing) code" 404 "$(status "$EDGE/$LC")"

echo "== 3. Redirect through the edge: 302, edge caches, browser never reuses"
H=$(c -o /dev/null -D - "$EDGE/$ALIAS" | tr -d '\r')
check "status" "HTTP/1.1 302 Found" "$(echo "$H" | head -1)"
check "Location" "https://example.org/launch" "$(echo "$H" | awk 'tolower($1)=="location:"{print $2}')"
check "first request is an edge miss" "Miss" "$(echo "$H" | awk 'tolower($1)=="x-cache:"{print $2}')"
check "browser Cache-Control" "private, no-store" "$(echo "$H" | awk -F': ' 'tolower($1)=="cache-control"{print $2}')"
check "second request is an edge hit" "Hit" "$(header X-Cache "$EDGE/$ALIAS" | awk '{print $1}')"
check "direct origin Cache-Control" "private, no-store" "$(header Cache-Control "$ORIGIN/$ALIAS")"
check "origin→edge Cache-Control (s-maxage ≤ 60)" "public, max-age=0, s-maxage=60" "$(header Cache-Control -H 'X-Edge-Auth: local-edge-secret' "$ORIGIN/$ALIAS")"
check "unknown code → 404" 404 "$(status "$EDGE/zz$RUN")"

echo "== 4. Edge expiry: s-maxage capped by link lifetime"
EXP=$(create -H 'authorization: Bearer dev-key-alice' -d '{"long_url":"https://example.com/expiring","expires_in_seconds":4}' | json "['short_code']")
check "fresh link redirects" 302 "$(status "$EDGE/$EXP")"
check "edge-cached copy (hit)" "Hit" "$(header X-Cache "$EDGE/$EXP" | awk '{print $1}')"
SM=$(header Cache-Control -H 'X-Edge-Auth: local-edge-secret' "$ORIGIN/$EXP" | sed -E 's/.*s-maxage=([0-9]+).*/\1/')
[ "${SM:-99}" -le 4 ] && ok "origin s-maxage capped at remaining lifetime ($SM s)" || bad "s-maxage not capped ($SM)"
sleep 5
check "after expiry the edge no longer serves it" 404 "$(status "$EDGE/$EXP")"

echo "== 5. Disable → edge invalidation, Redis tombstone, L1 eviction"
DIS=$(create -H 'authorization: Bearer dev-key-alice' -d '{"long_url":"https://example.com/to-disable"}' | json "['short_code']")
for _ in 1 2 3; do status "$EDGE/$DIS" >/dev/null; done
check "warm at the edge" "Hit" "$(header X-Cache "$EDGE/$DIS" | awk '{print $1}')"
T0=$(date +%s%N)
check "owner disables" 200 "$(status -X POST "$API/api/v1/links/$DIS/disable" -H 'authorization: Bearer dev-key-alice' -H 'content-type: application/json' -d '{"reason":"smoke"}')"
for _ in $(seq 1 100); do s=$(status "$EDGE/$DIS"); [ "$s" == 404 ] && break; sleep 0.05; done
T1=$(date +%s%N)
check "edge stops redirecting after disable" 404 "$s"
echo "     disable → edge 404 observed after $(( (T1-T0)/1000000 )) ms (bound: Cache:EdgeMaxTtl = 60 s)"
check "origin replicas stop redirecting" 404 "$(status "$ORIGIN/$DIS")"
check "Redis holds a version-fenced tombstone" "2|I" "$(docker compose exec -T redis redis-cli GET "us:l:$DIS" | cut -c1-3)"
check "re-using a retired code as an alias → 409" 409 "$(status -X POST "$API/api/v1/shorten" -H 'authorization: Bearer dev-key-bob' -H 'content-type: application/json' -d "{\"long_url\":\"https://x.example\",\"custom_alias\":\"$DIS\"}")"

echo "== 6. Analytics: edge hits + misses + direct origin counted once; geo/device/referrer enriched"
REPLAY_FROM_MS=$(( $(date +%s) * 1000 - 5000 ))   # replay point for §7 (only this run's events, not the whole topic)
AN=$(create -H 'authorization: Bearer dev-key-alice' -d '{"long_url":"https://example.com/analytics"}' | json "['short_code']")
for i in $(seq 1 20); do
  cc=$([ $((i % 2)) -eq 0 ] && echo DE || echo JP)
  ua=$([ $((i % 4)) -eq 0 ] && echo "Mozilla/5.0 (iPhone) Mobile" || echo "Mozilla/5.0 (Windows NT 10.0)")
  status -H "X-Emulator-Viewer-Country: $cc" -H "X-Emulator-Client-IP: 203.0.113.$((i % 10))" -A "$ua" -e "https://news.example/item/$i" "$EDGE/$AN" >/dev/null
done
for i in 1 2 3 4 5; do status -A "curl/smoke" "$ORIGIN/$AN" >/dev/null; done   # bypassing the edge: the origin records these
status -H 'X-Edge-Auth: local-edge-secret' "$ORIGIN/$AN" >/dev/null           # "via edge" at origin: edge log owns it → not counted here
TOTAL=$(wait_total "$AN" 25 30)
check "total clicks = 20 edge + 5 origin (no double count)" 25 "$TOTAL"
S=$(stats "$AN")
check "country DE (edge-provided viewer country)" 10 "$(echo "$S" | bucket by_country DE)"
check "country JP" 10 "$(echo "$S" | bucket by_country JP)"
check "device mobile" 5 "$(echo "$S" | bucket by_device mobile)"
check "device bot (curl UA on direct origin hits)" 5 "$(echo "$S" | bucket by_device bot)"
check "referrer news.example (path stripped)" 20 "$(echo "$S" | bucket by_referrer news.example)"
# True distinct visitors (IP+UA): 10 IPs; 5 of them seen with two UAs → 15 at the edge, + 1 direct curl visitor = 16
U=$(echo "$S" | json "['unique_clicks']"); [ "$U" -ge 15 ] && [ "$U" -le 17 ] && ok "unique clicks ≈ 16 (HLL estimate $U)" || bad "unique clicks $U (expected ≈16)"
echo "     freshness: $(echo "$S" | json "['freshness']")"
check "bob cannot read alice's stats" 403 "$(status "$API/api/v1/stats/$AN" -H 'authorization: Bearer dev-key-bob')"
check "anonymous stats request → 401" 401 "$(status "$API/api/v1/stats/$AN")"
check "hourly range > 7 days → 400" 400 "$(status "$API/api/v1/stats/$AN?granularity=hour&from=2026-01-01&to=2026-01-20" -H 'authorization: Bearer dev-key-alice')"

if [ $SKIP_REPLAY -eq 0 ]; then
echo "== 7. Stream replay: rewind the consumer group to before §6, totals must not change"
docker compose stop worker >/dev/null 2>&1
for _ in $(seq 1 60); do st=$(docker compose exec -T redpanda rpk group describe analytics-aggregator 2>/dev/null | awk '/^STATE/{print $2}'); [ "$st" == "Empty" ] && break; sleep 1; done
docker compose exec -T redpanda rpk group seek analytics-aggregator --to "$REPLAY_FROM_MS" >/dev/null 2>&1 && ok "consumer group rewound to $(date -u -d @$((REPLAY_FROM_MS/1000)) +%T) (re-delivers every §6 event)" || bad "rpk group seek failed"
docker compose start worker >/dev/null 2>&1
for _ in $(seq 1 90); do lag=$(docker compose exec -T redpanda rpk group describe analytics-aggregator 2>/dev/null | awk '/^TOTAL-LAG/{print $2}'); st=$(docker compose exec -T redpanda rpk group describe analytics-aggregator 2>/dev/null | awk '/^STATE/{print $2}'); [ "$st" == "Stable" ] && [ "$lag" == "0" ] && break; sleep 2; done
check "worker re-consumed the whole topic (lag)" 0 "$lag"
check "total clicks unchanged after full replay" 25 "$(stats "$AN" | json "['total_clicks']")"
fi

echo "== 8. Error contract"
check "malformed JSON → 400" 400 "$(status -X POST "$API/api/v1/shorten" -H 'content-type: application/json' -d '{oops')"
check "non-http scheme → 400" 400 "$(status -X POST "$API/api/v1/shorten" -H 'content-type: application/json' -d '{"long_url":"javascript:alert(1)"}')"
check "blocked domain → 403" 403 "$(status -X POST "$API/api/v1/shorten" -H 'content-type: application/json' -d '{"long_url":"https://a.malware.test/x"}')"
check "reserved alias → 400" 400 "$(status -X POST "$API/api/v1/shorten" -H 'authorization: Bearer dev-key-alice' -H 'content-type: application/json' -d '{"long_url":"https://e.com","custom_alias":"Metrics"}')"
check "alias conflict → 409" 409 "$(status -X POST "$API/api/v1/shorten" -H 'authorization: Bearer dev-key-bob' -H 'content-type: application/json' -d "{\"long_url\":\"https://e.com\",\"custom_alias\":\"$ALIAS\"}")"
check "invalid API key → 401" 401 "$(status -X POST "$API/api/v1/shorten" -H 'authorization: Bearer nope' -H 'content-type: application/json' -d '{"long_url":"https://e.com"}')"
IP="198.51.100.$((RUN % 250))"
for i in $(seq 1 10); do status -X POST "$API/api/v1/shorten" -H "X-Emulator-Client-IP: $IP" -H 'content-type: application/json' -d '{"long_url":"https://e.com/q"}' >/dev/null; done
H=$(c -o /dev/null -D - -X POST "$API/api/v1/shorten" -H "X-Emulator-Client-IP: $IP" -H 'content-type: application/json' -d '{"long_url":"https://e.com/q"}' | tr -d '\r')
check "11th anonymous create from one IP within the hour → 429" "HTTP/1.1 429 Too Many Requests" "$(echo "$H" | head -1)"
RA=$(echo "$H" | awk 'tolower($1)=="retry-after:"{print $2}'); [ -n "$RA" ] && ok "Retry-After present ($RA s)" || bad "Retry-After missing"
check "OpenAPI document" 200 "$(status "$API/openapi/v1.json")"
c "$API/openapi/v1.json" | python3 -m json.tool > docs/openapi.json 2>/dev/null || c "$API/openapi/v1.json" > docs/openapi.json

if [ $SKIP_OUTAGE -eq 0 ]; then
echo "== 9. Redis outage: redirects continue from DynamoDB; readiness degraded"
OUT=$(create -H 'authorization: Bearer dev-key-alice' -d '{"long_url":"https://example.com/redis-outage"}' | json "['short_code']")
docker compose stop redis >/dev/null 2>&1
check "redirect during Redis outage (origin)" 302 "$(status "$ORIGIN/$OUT")"
check "unknown code during Redis outage is still an authoritative 404" 404 "$(status "$ORIGIN/nope$RUN")"
check "readiness stays 200 (Degraded)" 200 "$(status "$ORIGIN/healthz/ready")"
docker compose start redis >/dev/null 2>&1
for _ in $(seq 1 30); do [ "$(docker compose ps --format '{{.Service}} {{.Health}}' | awk '$1=="redis"{print $2}')" == healthy ] && break; sleep 1; done
sleep 2
check "redirect after Redis recovery" 302 "$(status "$ORIGIN/$OUT")"
fi

echo
echo "Smoke test: $PASS passed, $FAIL failed"
[ $FAIL -eq 0 ]
