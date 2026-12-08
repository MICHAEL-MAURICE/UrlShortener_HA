# ADR-0005: 302 everywhere; independent browser and edge cache policies; log-based click capture

**Status:** accepted

## Context
- A `301`, or a browser-cacheable `302`, would let repeat visits skip every layer that can count a click, and would
  keep redirecting after a link is disabled.
- Without shared caching, every redirect reaches a region. A viral link concentrates on one key.

## Decision
1. **Status**: every successful redirect is `302 Found` with `Location`, including edge-served ones.
2. **Browser policy**: `Cache-Control: private, no-store`.
   - Direct origin responses carry it.
   - For edge traffic, the CloudFront viewer-response function (`deploy/aws/edge/viewer-response.js`) rewrites
     every 3xx to it, whatever the edge TTL.
3. **Edge policy**: only for requests that carry the secret `X-Edge-Auth` origin header, the origin returns
   `public, max-age=0, s-maxage=min(Cache:EdgeMaxTtl = 60 s, remaining link lifetime)`. The edge therefore enforces
   the response lifetime on its own: it can never serve past `expires_at`, and at most 60 s past a disable. Purges
   shorten that in practice; 339 ms was measured locally. The CloudFront cache policy uses `max_ttl = 60` as a
   second bound. 404 and 503 are `no-store` and `error_caching_min_ttl = 0` (no negative caching at the edge).
4. **Capture point = the layer that served the response**:
   - CloudFront real-time logs (100 % sampling) record every request, cache hit or miss. A bridge Lambda turns
     302 GETs into click events with `event_id = x-edge-request-id`.
   - The origin does **not** publish clicks for trusted edge traffic (`Analytics:EdgeCapturesClicks`). It publishes
     only for direct traffic, for example during an edge bypass.
   - If both ever publish, they share the event id and the worker deduplicates, so each click is counted exactly once.
5. **Delivery semantics**: CloudFront real-time log delivery is best effort (seconds of latency, rare loss). Kinesis
   → Lambda is at-least-once with bisect-on-error and a DLQ. The worker is idempotent. Edge loss is measured by
   reconciling CloudFront `Requests` (302 behavior) against ingested edge clicks.

If a CDN cannot meet steps 2–4 (enforce TTL ≤ lifetime, rewrite the viewer header, log hits), the fallback is to
disable shared caching of the 302 (`Edge:Mode=None`) and rely on the regional L1 and Redis. The code supports both
modes.

## Consequences
- The viral-link load at the origin is about one request per key per `s-maxage` per Origin Shield.
- The edge request bill becomes the dominant cost ([capacity](../capacity-and-cost.md#cost)).
- The local edge emulator implements the same contract and is exercised by `scripts/smoke.sh`.
