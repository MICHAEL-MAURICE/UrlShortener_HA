A/B of the log throttle under a mapping-store outage: DynamoDB Local is `docker pause`d after warm-up, so every
L1/Redis miss fails (timeout → 503) and — before the change — logs one warning per failure. Workload: uniform over
200k seeded links, read-only, 3,000 rps open loop, through HAProxy. Images: before = LinkResolver/RedisRateLimiter
warnings unthrottled (built from the same tree with only that change reverted); after = current code.
Order alternates before/after, 2 repetitions. Each directory: load/summary.json, locks.txt (Monitor wait attribution).
