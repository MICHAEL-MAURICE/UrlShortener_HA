# Abuse prevention, security, privacy and retention

## 1. Creation controls (in order: validation → abuse checks → quota)

| Control | Implementation | Result |
|---|---|---|
| URL structure | `DestinationUrl.Validate`: absolute http(s), host present, ≤ 2048 chars | `400 invalid_url` |
| Unsafe destinations | credentials in URL (`https://bank@evil/`); `localhost`/`*.local`/`*.internal`/single-label hosts; loopback, RFC 1918, link-local (incl. `169.254.169.254` metadata), CGNAT, multicast, IPv6 ULA/link-local, IPv4-mapped forms; this service's own host (redirect loops) | `403 destination_blocked` (+ `abuse.blocks{reason}`) |
| Known-bad domains | config `Abuse:BlockedDomains` + SQL `blocked_domains`, refreshed every 60 s; matches the host **and every parent domain** | `403 destination_blocked` |
| Alias rules | 4–32 `[A-Za-z0-9_-]`, alphanumeric first and last character, reserved words case-insensitive | `400 invalid_alias` |
| Quotas | distributed sliding window in Redis (one atomic Lua call, shared by all replicas); configurable defaults 10/h per anonymous IP, 100/h per registered user, 10,000/h per premium user, plus per-user overrides | `429 quota_exceeded` + `Retry-After` computed from the window |
| Quota store unavailable | per-instance fallback window with the same limit (more permissive by the replica count), logged and counted | creation continues |
| Abuse reports | `POST /links/{code}/report`, 20/h per IP, reporter IP stored only as an HMAC | admin queue |

**Trusted proxies**:
- `X-Forwarded-For` is honored only from addresses in `Network:TrustedProxies`: the ALB subnets in production, the
  edge emulator's fixed IP (`172.30.0.10`) locally. The forward limit is 2 (CloudFront → ALB).
- Anyone else's `X-Forwarded-For` is ignored, so a client cannot rotate a spoofed IP to dodge the per-IP quota.
- The ALB only accepts CloudFront's origin-facing prefix list and requires the secret `X-Edge-Auth` header, so the
  origin cannot be reached around the edge.

**Outbound scanning**:
- Not implemented on purpose. A reputation scanner that fetches destinations is SSRF-prone and slow, so it must never
  run on the create or redirect path.
- Recommended shape: an async worker consuming a `links-created` topic, running in an isolated VPC subnet with
  egress-only internet access, no route to internal CIDRs or the metadata endpoint, a short timeout and no redirect
  following.
- It would call the same disable API with an admin service identity.

## 2. Edge DDoS and bot controls (Terraform `edge.tf`)

- **Shield Standard**: automatic L3/L4 protection on CloudFront. **Shield Advanced** is recommended at this volume:
  DDoS response team, cost protection, and WAF request fees included.
- **WAF on CloudFront**:
  - Amazon IP reputation list.
  - Core rule set.
  - Per-IP rate limit across all paths (6,000 / 5 min).
  - Per-IP rate limit on `/api/v1/shorten` (300 / 5 min). This is a backstop; the app limiter is authoritative and
    plan-aware.
  - Bot Control (common) scoped to `/api/*`. Redirect traffic from link-preview bots is legitimate; it is classified
    as `device=bot` in analytics, not blocked.
- **Origin protection**: ALB security group limited to the CloudFront prefix list, and a secret-header listener rule
  (`403` otherwise). Health checks may reach `/healthz/ready` only.

## 3. Link-disable workflow

1. A report arrives (`POST /report`), or detection fires (blocklist hit, spike in `abuse.blocks`, an external feed).
2. Trust & safety reviews `GET /api/v1/admin/abuse-reports`.
3. Admin calls `POST /api/v1/links/{code}/disable {"reason":"phishing"}`.
   - The store state change is conditional and versioned, and the code is never reissued.
   - Write region: Redis tombstone and L1 pub/sub, immediate.
   - Other regions: stream invalidator, ~1 s.
   - Edge: purge, measured 0.33 s locally, bounded at 60 s.
   - The open reports for the code are resolved.
4. The owner can also disable or delete their own links. Owners cannot re-enable a link; nobody can.
5. For a whole bad destination domain, add it to `blocked_domains`. New creates are blocked within 60 s; existing
   links are disabled in bulk (runbook C).

## 4. Authentication and authorization

- API keys in `Authorization: Bearer` or `X-Api-Key`. Only SHA-256 hashes are stored. Lookups are cached for 60 s
  (negative results for 10 s).
- **Owner-only**: link details, disable, delete and stats are allowed for the owner (`user_id` on the mapping item,
  which is authoritative) or an admin.
- **Analytics access for anonymously created links**: these links have no owner, so their stats are visible **only
  to administrators** (`403` for any other authenticated user, `401` unauthenticated). Users who want analytics
  create links with an API key. Rationale: anyone could otherwise read another visitor's traffic data by guessing or
  observing a code. A per-link secret management token would be the alternative; it was not chosen because it is a
  bearer secret embedded in URLs and logs.
- Invalid keys are `401`, never a silent downgrade to anonymous.

## 5. Privacy and retention

| Data | Where | Retention | Notes |
|---|---|---|---|
| Full client IP | capture layer memory only (redirect host / edge log record / bridge Lambda) | not persisted by us; CloudFront real-time log records in Kinesis for 24 h | never written to Kafka, SQL or logs |
| IP prefix (/24, /48) | Kafka `click-events` | 7 days (topic retention) | used only for coarse geo when the edge gave no country |
| Visitor hash = HMAC-SHA256(key, IP \| UA), 64 bits | Kafka, `raw_clicks` | 30 days (`Analytics:RawRetention`), then purged | the key lives in Secrets Manager; rotating it breaks uniqueness continuity across the rotation |
| User agent string | Kafka only | 7 days | the worker stores only the device class |
| Referrer | Kafka (full) → SQL (domain only) | 7 days / aggregates | path and query are dropped (they often carry tokens) |
| Country, device, referrer domain, counts | aggregates | indefinitely (historical analytics) | no personal data |
| HLL sketches | `click_daily_unique` | indefinitely | registers of hashed values; cannot be reversed to visitors |
| Destination URLs | DynamoDB; archive after `ArchiveAfter` (365 d) of inactivity or expiry | archive per legal policy | not in logs or traces |
| Reporter IP | `abuse_reports.reporter_ip_hash` (HMAC) | case lifetime | |

The retention job runs in the worker every `Maintenance:Interval` (1 h in production). It deletes raw clicks older
than the window in batches of 5,000, and archives old inactive mappings. Production partitions `raw_clicks` by day so
retention is a metadata-only `DROP PARTITION`. Before the window ends, raw rows are aggregated continuously, so
"aggregate older data" happens at ingestion time; nothing is lost when raw rows expire.

## 6. Container and supply-chain posture

- **Images**: Ubuntu chiseled (distroless: no shell, no package manager), running as non-root uid 1654.
  Framework-dependent publish for the target RID only.
- **Packages**: central package management with pinned versions (`Directory.Packages.props`).
- **Secrets**: never baked into images. In production they come from Secrets Manager via ECS `secrets`. The local
  compose file contains only obviously local credentials.
- **IAM**: the task role is least-privilege: specific DynamoDB actions on one table, ARC read on one control,
  CloudFront invalidation on one distribution, telemetry. The execution role can read only the listed secrets.
