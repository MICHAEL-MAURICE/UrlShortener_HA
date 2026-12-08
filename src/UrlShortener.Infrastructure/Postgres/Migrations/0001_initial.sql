-- Control plane (users, ownership, plans, quotas, abuse) and the click reporting store.
-- Every statement is idempotent; the runner also records applied versions.

CREATE TABLE IF NOT EXISTS plans (
    name            text PRIMARY KEY,
    description     text NOT NULL
);

CREATE TABLE IF NOT EXISTS users (
    id                      text PRIMARY KEY,
    display_name            text NOT NULL,
    plan                    text NOT NULL REFERENCES plans(name),
    is_admin                boolean NOT NULL DEFAULT false,
    api_key_hash            text NOT NULL UNIQUE,       -- SHA-256 hex of the API key; raw keys are never stored
    quota_override_per_hour integer NULL,               -- per-user override of the plan quota
    created_at              timestamptz NOT NULL DEFAULT now(),
    disabled_at             timestamptz NULL
);

-- Ownership/lifecycle index. The DynamoDB mapping item is authoritative; this table serves
-- "my links" listings and archival scans.
CREATE TABLE IF NOT EXISTS links (
    short_code          text PRIMARY KEY,
    user_id             text NULL,
    is_custom           boolean NOT NULL,
    status              text NOT NULL,
    created_at          timestamptz NOT NULL,
    expires_at          timestamptz NULL,
    status_changed_at   timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_links_user ON links (user_id, created_at DESC);
CREATE INDEX IF NOT EXISTS ix_links_retired ON links (status_changed_at) WHERE status IN ('Disabled', 'Deleted');
CREATE INDEX IF NOT EXISTS ix_links_expiring ON links (expires_at) WHERE status = 'Active';

-- Cold copy of archived mappings (S3 + Glacier in production).
CREATE TABLE IF NOT EXISTS link_archive (
    short_code      text PRIMARY KEY,
    long_url        text NOT NULL,
    user_id         text NULL,
    created_at      timestamptz NOT NULL,
    expires_at      timestamptz NULL,
    final_status    text NOT NULL,
    archived_at     timestamptz NOT NULL
);

-- Range allocator: one row per region slot. IDs in a slot are disjoint from every other slot.
CREATE TABLE IF NOT EXISTS id_allocator (
    slot        integer PRIMARY KEY,
    region      text NOT NULL,
    slot_start  bigint NOT NULL,
    slot_end    bigint NOT NULL,      -- exclusive
    next_id     bigint NOT NULL,
    epoch       bigint NOT NULL,      -- last write-lease epoch seen; a higher epoch triggers a safety gap
    updated_at  timestamptz NOT NULL DEFAULT now(),
    CHECK (next_id >= slot_start AND next_id <= slot_end)
);

CREATE TABLE IF NOT EXISTS blocked_domains (
    domain      text PRIMARY KEY,
    reason      text NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS abuse_reports (
    id                  bigserial PRIMARY KEY,
    short_code          text NOT NULL,
    reason              text NOT NULL,
    details             text NULL,
    reporter_user_id    text NULL,
    reporter_ip_hash    text NOT NULL,
    status              text NOT NULL DEFAULT 'open',
    created_at          timestamptz NOT NULL,
    resolved_at         timestamptz NULL,
    resolution          text NULL
);
CREATE INDEX IF NOT EXISTS ix_abuse_open ON abuse_reports (created_at) WHERE status = 'open';
CREATE INDEX IF NOT EXISTS ix_abuse_code ON abuse_reports (short_code);

-- ---------- Analytics reporting store ----------
-- Raw enriched clicks, kept for Analytics:RawRetention (default 30 days). event_id is the dedupe key
-- that makes replay and duplicate delivery idempotent. No IP and no user-agent string is stored.
CREATE TABLE IF NOT EXISTS raw_clicks (
    event_id        text PRIMARY KEY,
    short_code      text NOT NULL,
    occurred_at     timestamptz NOT NULL,
    country         text NOT NULL,
    device          text NOT NULL,
    referrer        text NOT NULL,
    visitor_hash    bigint NOT NULL,
    source          text NOT NULL,
    ingested_at     timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_raw_clicks_time ON raw_clicks (occurred_at);

-- Aggregates are kept after raw rows age out (historical analytics survive disable/delete/archive).
CREATE TABLE IF NOT EXISTS click_hourly (
    short_code      text NOT NULL,
    bucket_start    timestamptz NOT NULL,
    clicks          bigint NOT NULL,
    PRIMARY KEY (short_code, bucket_start)
);

CREATE TABLE IF NOT EXISTS click_daily_dim (
    short_code  text NOT NULL,
    day         date NOT NULL,
    dim         text NOT NULL,      -- country | device | referrer
    value       text NOT NULL,
    clicks      bigint NOT NULL,
    PRIMARY KEY (short_code, day, dim, value)
);

-- One HyperLogLog sketch (p=12, 4 KiB) per link per day; merged across a range for unique clicks.
CREATE TABLE IF NOT EXISTS click_daily_unique (
    short_code  text NOT NULL,
    day         date NOT NULL,
    sketch      bytea NOT NULL,
    PRIMARY KEY (short_code, day)
);

CREATE TABLE IF NOT EXISTS analytics_watermarks (
    consumer            text PRIMARY KEY,   -- topic/partition
    processed_through   timestamptz NOT NULL,
    updated_at          timestamptz NOT NULL
);
