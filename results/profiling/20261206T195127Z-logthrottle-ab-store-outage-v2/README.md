A/B of the log throttle under a mapping-store outage, v2. Per run: recreate the redirect replicas with the image
under test, warm the stack, request every key of the Zipf-50k dataset once (--prewarm 1) so Redis holds the set,
then `docker pause` DynamoDB Local and run 3,000 rps read-only Zipf through HAProxy for 40 s with dotnet-trace on one
replica. Keys still in L1/Redis should keep redirecting; only misses can fail. before = per-failure warnings (built
from the same tree with only the throttle reverted); after = current code. Order alternates, 2 repetitions.

## Result (ab.csv)

| run (in order) | errors (503) | p95 ms | Monitor wait in 15 s trace | log lines, 2 replicas, 70 s |
|---|---|---|---|---|
| before r1 | 13.2 % | 403 | 4.13 s | 8,951 |
| after r1 | 3.1 % | 13.4 | 1.77 s | 34 |
| before r2 | 1.6 % | 8.8 | 1.36 s | 1,895 |
| after r2 | 0.13 % | 6.3 | 0.89 s | 28 |

- **Log volume: confirmed.** Before, one warning per failed lookup; after, one per replica per 5 s (with a count of
  suppressed warnings). That is a 99.6 %+ reduction while failures are happening.
- **Latency and lock wait: not separable in this experiment.** The share of misses fell steadily across the sequence
  (13 % → 3 % → 1.6 % → 0.1 %), regardless of the image, because Redis kept filling up (the 3 s prewarm did not cover
  all 50k keys before the pause). Lock wait follows the failure count in both variants. The healthy-state baseline is
  ~1.5 s per 15 s trace.
- The change is kept because it bounds log volume (I/O, log-pipeline cost, and the risk of the console queue
  dropping or blocking) during dependency outages, at no measurable cost. It is **not** claimed as a throughput
  improvement.
