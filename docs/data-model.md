# Data model

## 1. URL mapping — DynamoDB `url_mappings` (authoritative)

Partition key `short_code` (S). No sort key, no indexes, on-demand capacity, Streams `NEW_AND_OLD_IMAGES`,
global table, PITR. Code: `src/UrlShortener.Infrastructure/DynamoDb/DynamoLinkStore.cs`.

| Attribute | Type | Notes |
|---|---|---|
| `short_code` | S | Case-sensitive. Generated: exactly 7 Base62 chars. Alias: 4–32 of `[A-Za-z0-9_-]`, alphanumeric first and last character. One namespace for both. |
| `long_url` | S | Normalized absolute http(s) URL, ≤ 2048 chars. **Removed** when archived (moved to cold storage). |
| `created_at` | S | UTC, ISO-8601 with ms and `Z` |
| `expires_at` | S? | UTC. Default `Links:DefaultExpiry` (730 d), bounded `[MinExpiry, MaxExpiry]` (60 s .. 3650 d) |
| `user_id` | S? | Owner; absent for anonymous links. Authoritative for authorization. |
| `is_custom` | BOOL | Alias vs generated |
| `is_active` | BOOL | `status == Active` (kept for readers that only need a flag) |
| `status` | S | `Active` · `Disabled` · `Deleted` · `Archived` |
| `version` | N | 1 at creation, +1 on every state change. Fences every cache fill. |
| `updated_at` | S | UTC |
| `created_region` | S | Write region at creation (failover reconciliation) |
| `status_reason` | S | e.g. `phishing`, `owner_deleted`, `archived` |

There are no counters or click data in this item, by design.

Example item:

```json
{ "short_code": "nI4YX43", "long_url": "https://example.com/articles/2026/launch?utm_source=newsletter",
  "created_at": "2026-11-18T23:46:14.431Z", "expires_at": "2028-11-17T23:46:14.431Z",
  "is_custom": false, "is_active": true, "status": "Active", "version": 1,
  "updated_at": "2026-11-18T23:46:14.431Z", "created_region": "local-1" }
```

Control item: `short_code = "~write-lease"` (`~` can never be a code character) with `holder`, `epoch`, `since`.

### Lifecycle

```mermaid
stateDiagram-v2
  [*] --> Active: conditional insert (version 1)
  Active --> Disabled: owner or admin
  Active --> Deleted: owner (soft delete)
  Disabled --> Deleted
  Active --> Archived: expired ≥ ArchiveAfter
  Disabled --> Archived: inactive ≥ ArchiveAfter
  Deleted --> Archived: inactive ≥ ArchiveAfter
```

Rules:
- No transition back to `Active` exists (`LinkMapping.CanTransition`).
- Every transition is a conditional `UpdateItem … IF version = :expected`.
- Retired items are never deleted. The item, or its archived tombstone without `long_url`, keeps owning the key, so
  a code is never reissued: a new alias with the same name loses the conditional insert (`409`).

## 2. Regional cache — Redis

| Key | Value | TTL |
|---|---|---|
| `{prefix}l:{code}` | `{version}\|{A\|M\|I}\|{expiresUnixMs or 0}\|{long_url}` | Active: min(15 min ± 10 %, remaining lifetime). Missing (M, version 0): 30 s ± 10 %. Inactive (I): 24 h ± 10 %. |
| `{{prefix}rl:{bucket}}:{window}` | integer counter (sliding window, current + previous) | 2 × window |
| `{prefix}invalidations` (pub/sub channel) | `{state}\|{version}\|{code}` | — |
| `{prefix}stream-invalidator-leader` | instance id | 15 s lease |

`prefix` defaults to `us:`. All writes to `l:` keys go through the compare-and-set Lua script (never replace a higher
version). See [caching.md](caching.md).

## 3. SQL — PostgreSQL / Aurora (`src/UrlShortener.Infrastructure/Postgres/Migrations/0001_initial.sql`)

```mermaid
erDiagram
  plans ||--o{ users : "plan"
  users ||--o{ links : "owns (index)"
  links ||--o| link_archive : "archived copy"
  links ||--o{ abuse_reports : "reported"
  links ||--o{ click_hourly : ""
  links ||--o{ click_daily_dim : ""
  links ||--o{ click_daily_unique : ""
  plans { text name PK; text description }
  users { text id PK; text display_name; text plan FK; bool is_admin; text api_key_hash UK; int quota_override_per_hour; timestamptz created_at; timestamptz disabled_at }
  links { text short_code PK; text user_id; bool is_custom; text status; timestamptz created_at; timestamptz expires_at; timestamptz status_changed_at }
  link_archive { text short_code PK; text long_url; text user_id; timestamptz created_at; timestamptz expires_at; text final_status; timestamptz archived_at }
  id_allocator { int slot PK; text region; bigint slot_start; bigint slot_end; bigint next_id; bigint epoch }
  blocked_domains { text domain PK; text reason; timestamptz created_at }
  abuse_reports { bigserial id PK; text short_code; text reason; text details; text reporter_user_id; text reporter_ip_hash; text status; timestamptz created_at }
  raw_clicks { text event_id PK; text short_code; timestamptz occurred_at; text country; text device; text referrer; bigint visitor_hash; text source }
  click_hourly { text short_code PK; timestamptz bucket_start PK; bigint clicks }
  click_daily_dim { text short_code PK; date day PK; text dim PK; text value PK; bigint clicks }
  click_daily_unique { text short_code PK; date day PK; bytea sketch }
  analytics_watermarks { text consumer PK; timestamptz processed_through; timestamptz updated_at }
```

Notes:
- **API keys** are stored only as SHA-256 hashes.
- **Quotas**:
  - Plan limits come from configuration: `Quotas:AnonymousPerHour` 10, `RegisteredPerHour` 100, `PremiumPerHour` 10,000.
  - A per-user `quota_override_per_hour` overrides the plan limit.
  - The limiter state lives in Redis, not SQL.
- **`links`** is an index for listing and archival scans. The DynamoDB item stays authoritative.
- **`raw_clicks`** contains no IP and no user-agent string: only country, device class, referrer domain and a keyed
  64-bit visitor hash. It is purged after `Analytics:RawRetention` (30 d). In production it is partitioned by day so
  purging is `DROP PARTITION`.
- **`click_daily_unique.sketch`** is a 4096-byte HyperLogLog register array (p = 12).

## 4. Click event — Kafka topic `click-events` (JSON, snake_case)

Key: `event_id`. Schema: `src/UrlShortener.Domain/Analytics/ClickEvent.cs`.

```json
{
  "event_id": "0f5c3e2a9b7d4c1e8a6f2b3c4d5e6f70",
  "short_code": "AbC1234",
  "occurred_at": "2026-11-18T23:23:01.412Z",
  "source": "edge",
  "cache_status": "hit",
  "ip_prefix": "203.0.113.0/24",
  "visitor_hash": 11871604721938871234,
  "user_agent": "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) Mobile/15E148",
  "referrer": "https://news.example/item/42",
  "country": "DE",
  "degraded": false
}
```

Field notes:
- `event_id`: the CloudFront `x-edge-request-id` for edge captures, or a UUIDv7 for origin captures.
- `source`: `edge` or `origin`.
- `cache_status`: `hit`, `miss` or `origin`.
- `ip_prefix`: /24 for IPv4, /48 for IPv6. The full IP never leaves the capture layer.
- `country`: comes from a trusted edge header only.
- `degraded`: `true` means user-agent and referrer were shed under overload.
