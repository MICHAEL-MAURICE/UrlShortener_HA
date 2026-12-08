# API reference

- **Base URL**: production `https://<domain>`; locally `http://localhost:8080` (edge) or `http://localhost:8090` (API host).
- **OpenAPI 3.1**: `GET /openapi/v1.json`. A generated copy is in [openapi.json](openapi.json).
- **JSON**: snake_case.
- **Timestamps**: UTC ISO-8601 with `Z`.
- **Authentication** (optional for creation): `Authorization: Bearer <api key>` (or `X-Api-Key`). A key that does not
  match is `401`; it never silently downgrades to anonymous.

All examples below are real responses captured from the local stack (`Date`/`Server` headers omitted).

## Endpoints

| Method | Path | Auth | Success | Errors |
|---|---|---|---|---|
| `POST` | `/api/v1/shorten` | optional | `201` | 400, 401, 403, 409, 429, 503 |
| `GET` | `/{shortCode}` *(redirect host)* | none | `302` | 404, 503 |
| `GET` | `/api/v1/stats/{shortCode}?from=&to=&granularity=day\|hour` | owner or admin | `200` | 400, 401, 403, 404 |
| `GET` | `/api/v1/links/{shortCode}` | owner or admin | `200` | 401, 403, 404 |
| `POST` | `/api/v1/links/{shortCode}/disable` | owner or admin | `200` | 401, 403, 404, 409, 503 |
| `DELETE` | `/api/v1/links/{shortCode}` | owner or admin | `204` | 401, 403, 404, 503 |
| `POST` | `/api/v1/links/{shortCode}/report` | none (rate limited per IP) | `202` | 400, 404, 429 |
| `GET` | `/api/v1/admin/abuse-reports?limit=` | admin | `200` | 401, 403 |
| `GET` | `/healthz/live`, `/healthz/ready`, `/metrics` | none (not routed by the edge in production) | `200` | 503 |

## POST /api/v1/shorten

| Field | Type | Required | Rules |
|---|---|---|---|
| `long_url` | string | yes | Absolute `http`/`https`, ≤ 2048 chars. Rejected (403): credentials in the URL; localhost, private, link-local, metadata or single-label hosts; this service's own host; blocked domains (including subdomains). |
| `custom_alias` | string | no | 4–32 chars `[A-Za-z0-9_-]`, starts and ends alphanumeric, not a reserved word (case-insensitive: `api`, `admin`, `healthz`, `metrics`, `openapi`, `stats`, …). Case-sensitive. |
| `expires_at` | UTC timestamp | no | Absolute expiry. Mutually exclusive with `expires_in_seconds`. |
| `expires_in_seconds` | integer | no | Relative expiry. |

If no expiry is given, `Links:DefaultExpiry` applies (730 days). Expiry must be within `[Links:MinExpiry (60 s),
Links:MaxExpiry (3650 d)]`.

Quota per rolling hour (distributed sliding window), configurable:

| Caller | Limit | Key |
|---|---|---|
| Anonymous | 10 | per client IP (from the trusted proxy) |
| Registered | 100 | per user |
| Premium | 10,000 | per user |

A per-user override (`users.quota_override_per_hour`) beats the plan limit.

Anonymous creation:

```http
POST /api/v1/shorten
Content-Type: application/json

{"long_url":"https://example.com/articles/2026/launch?utm_source=newsletter"}
```
```http
HTTP/1.1 201 Created
Content-Type: application/json; charset=utf-8
Location: http://localhost:8080/nI4YX43

{"short_code":"nI4YX43","short_url":"http://localhost:8080/nI4YX43","long_url":"https://example.com/articles/2026/launch?utm_source=newsletter","created_at":"2026-11-18T23:46:14.431Z","expires_at":"2028-11-17T23:46:14.431Z","is_custom":false}
```

Authenticated, custom alias, absolute expiry:

```bash
curl -s -X POST http://localhost:8080/api/v1/shorten -H 'authorization: Bearer dev-key-alice' -H 'content-type: application/json' \
  -d '{"long_url":"https://example.org/spring-sale","custom_alias":"spring-sale-26","expires_at":"2026-12-31T23:59:59Z"}'
```
```json
{"short_code":"spring-sale-26","short_url":"http://localhost:8080/spring-sale-26","long_url":"https://example.org/spring-sale","created_at":"2026-11-18T23:46:14.501Z","expires_at":"2026-12-31T23:59:59Z","is_custom":true}
```

Shortening the same `long_url` again always returns a **new** code with its own analytics. Only aliases are
user-chosen.

## GET /{shortCode}

```http
GET /AbC1234            (through the edge)
HTTP/1.1 302 Found
Cache-Control: private, no-store
Location: https://example.org/launch
X-Cache: Hit from edge-emulator
```

| Situation | Response |
|---|---|
| Active, not expired | `302`, `Location: <long_url>` |
| Unknown, malformed, expired, disabled, deleted, archived | `404` `application/problem+json`, `Cache-Control: no-store` |
| Mapping cannot be resolved safely (store timeout or outage, or backpressure) | `503`, `Retry-After: 1`, `Cache-Control: no-store` |

Codes are case-sensitive: `/spring-sale-26` and `/Spring-Sale-26` are different keys.

## GET /api/v1/stats/{shortCode}

Query parameters:

| Parameter | Format | Default |
|---|---|---|
| `from`, `to` | UTC dates `YYYY-MM-DD`, inclusive | last 7 days |
| `granularity` | `day` or `hour` | `day` |

The range may span at most 90 days, and at most 7 days at hourly granularity. Owner or admin only. Links created
anonymously have no owner, so only admins can read their stats; to get stats, create links with an API key.
Historical stats remain available after disable, delete and archive.

```bash
curl -s "http://localhost:8080/api/v1/stats/stats-demo-8844" -H 'authorization: Bearer dev-key-alice'
```
```json
{"short_code":"stats-demo-8844","from":"2026-11-12","to":"2026-11-18","granularity":"day","total_clicks":25,"unique_clicks":16,"unique_clicks_method":"hyperloglog_p12_daily_merge (~1.6% std error); visitor = keyed hash of client IP + user agent","by_country":[{"key":"DE","clicks":10},{"key":"JP","clicks":10},{"key":"ZZ","clicks":5}],"by_device":[{"key":"desktop","clicks":15},{"key":"bot","clicks":5},{"key":"mobile","clicks":5}],"by_referrer":[{"key":"news.example","clicks":20},{"key":"(direct)","clicks":5}],"timeseries":[{"start":"2026-11-12T00:00:00+00:00","clicks":0},{"start":"2026-11-13T00:00:00+00:00","clicks":0},{"start":"2026-11-14T00:00:00+00:00","clicks":0},{"start":"2026-11-15T00:00:00+00:00","clicks":0},{"start":"2026-11-16T00:00:00+00:00","clicks":0},{"start":"2026-11-17T00:00:00+00:00","clicks":0},{"start":"2026-11-18T00:00:00+00:00","clicks":25}],"freshness":{"generated_at":"2026-11-18T23:57:27.015481Z","data_through":"2026-11-18T23:57:25.32616Z","lag_seconds":1.7,"target":"p95 freshness < 60 s under nominal load"}}
```

Traffic behind this response: 20 clicks through the edge (alternating `DE`/`JP` viewer country, 10 client IPs,
every 4th from a mobile UA, all with a `news.example` referrer) and 5 direct-origin clicks from `curl`. Each was
counted once. There are 16 distinct IP+UA visitors, and the HyperLogLog estimate is 16.

Dimension values:

| Dimension | Values | Limits |
|---|---|---|
| country | ISO-3166 alpha-2; `ZZ` = unknown | — |
| device | `desktop`, `mobile`, `tablet`, `bot`, `unknown`, `unrecorded` (detail shed under overload) | — |
| referrer | Domain only (path and query dropped); `(direct)` if none | Top 20 plus `(other)` |

`freshness.data_through` means every click that happened before that instant is included. When the analytics
pipeline is backlogged it falls behind; redirects are unaffected.

## Link lifecycle

```bash
curl -s -X POST http://localhost:8080/api/v1/links/spring-sale-26/disable -H 'authorization: Bearer dev-key-alice' \
  -H 'content-type: application/json' -d '{"reason":"campaign ended"}'
```
```json
{"short_code":"spring-sale-26","short_url":"http://localhost:8080/spring-sale-26","long_url":"https://example.org/spring-sale","created_at":"2026-11-18T23:46:14.501Z","expires_at":"2026-12-31T23:59:59Z","is_custom":true,"is_active":false,"status":"disabled","status_reason":"campaign ended","user_id":"user_alice"}
```

The response comes back immediately after the store write. The origin stops redirecting at once in the write
region, and the edge stops after its purge completes. Measured locally: ~0.3 s. The hard bound is
`Cache:EdgeMaxTtl` = 60 s. A request sent within that purge window can still be an edge hit; this was observed while
writing this document (`302`, `X-Cache: Hit`, `Age: 5`, issued right after the disable call). See
[caching.md](caching.md#stale-windows).

- `DELETE /api/v1/links/{code}` → `204`. Soft delete; analytics kept; the code stays owned forever.
- Disable and delete are terminal and idempotent. There is no re-enable path, so a stale cache fill cannot
  accidentally reactivate a retired link.

## Abuse reports

```bash
curl -s -X POST http://localhost:8080/api/v1/links/spring-sale-26/report -H 'content-type: application/json' \
  -d '{"reason":"spam","details":"unsolicited"}'
```
```json
{"report_id":2,"status":"open"}
```

- `reason` ∈ `phishing`, `malware`, `spam`, `illegal_content`, `other`.
- Reports are rate limited to 20/hour per IP (`Quotas:AbuseReportsPerHourPerIp`).
- Admins list open reports with `GET /api/v1/admin/abuse-reports` and act with the disable endpoint. An admin
  disable resolves the open reports for that code.

## Error contract

Every error is RFC 9457 `application/problem+json` with a stable `code` and the request's `trace_id`:

```json
{"type":"urn:urlshortener:error:alias_conflict","title":"Conflict","status":409,"detail":"The alias 'spring-sale-26' is already taken.","code":"alias_conflict","trace_id":"00-61c21f5c6196568b9ecedbd5cca8a3e9-fb28c1d2bf941d20-00"}
```

| Status | `code` values | When |
|---|---|---|
| 400 | `malformed_request`, `invalid_url`, `invalid_alias`, `invalid_expiry`, `invalid_range`, `invalid_granularity`, `invalid_reason` | Malformed JSON or invalid input |
| 401 | `unauthenticated` (+ `WWW-Authenticate: Bearer`) | Missing key where one is required, or an invalid key |
| 403 | `destination_blocked` | Unsafe or blocked destination |
| 403 | `forbidden` | Not the owner or admin |
| 404 | `not_found` | Unknown or retired link |
| 409 | `alias_conflict`, `invalid_transition` | Alias taken (exactly one concurrent winner) |
| 429 | `quota_exceeded` (+ `Retry-After` seconds, computed from the sliding window) | Creation or report quota |
| 500 | `internal_error` | Unexpected failure (details only in logs and traces) |
| 503 | `not_write_region`, `store_unavailable`, `id_allocation_unavailable`, `code_generation_exhausted`, `concurrent_update`, `service_unavailable` (+ `Retry-After`) | Dependency unavailable or region fenced |

Real examples:

```json
{"type":"urn:urlshortener:error:invalid_url","title":"Bad Request","status":400,"detail":"long_url must use http or https.","code":"invalid_url","trace_id":"00-2b8ccf144648f752aecf4c4a000cf763-c2ce7ed23c134a2f-00"}
{"type":"urn:urlshortener:error:destination_blocked","title":"Forbidden","status":403,"detail":"Destination is on the blocked list.","code":"destination_blocked","trace_id":"00-4c2e9437c431f48aa114ddccb61855df-d7f369aec5701903-00"}
{"type":"urn:urlshortener:error:unauthenticated","title":"Unauthorized","status":401,"detail":"Invalid API key.","code":"unauthenticated","trace_id":"00-b33c33a63af42f1491b6f702fd5e65c8-70040103ca1ffff2-00"}
{"type":"urn:urlshortener:error:forbidden","title":"Forbidden","status":403,"detail":"Only the link owner can access this link.","code":"forbidden","trace_id":"00-83273db57a3c056a069b1b5ba90fc925-20783f18fa1cc075-00"}
```
```http
HTTP/1.1 429 Too Many Requests
Content-Type: application/problem+json
Retry-After: 1177

{"type":"urn:urlshortener:error:quota_exceeded","title":"Too Many Requests","status":429,"detail":"Creation quota of 10 per 60 minutes exceeded.","code":"quota_exceeded","trace_id":"00-6184810fe261525d91c7a8cada16cf50-681d57fcbba7e07d-00"}
```
