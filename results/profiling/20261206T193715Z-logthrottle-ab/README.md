A/B of the log throttle with a HEALTHY mapping store: origin mixed (Zipf 50k, 100:1), 5,000 rps open loop, 40 s,
dotnet-trace attached to one redirect replica for 15 s. before = per-failure warnings (built from the same tree
with only the throttle reverted); after = current code. Order alternated, 2 repetitions. See ab.csv.

Result: no measurable effect. With a healthy store almost no lookup fails, so almost nothing is logged, and the
console logger is not contended in either variant. The large lock wait in results/profiling/redirect-cpu/ (38.8 s
of Monitor wait in 15 s, 48.5 % in ConsoleLoggerProcessor.Enqueue) was recorded while that run was in a degraded
state (60 % errors, store timeouts). That state was not reproduced here with either image, so its trigger remains
unexplained (likely a DynamoDB Local stall). The failure-mode A/B is in *-logthrottle-ab-store-outage/.

Note: "after" had a higher p95 in both repetitions (32 / 39 ms vs 27 / 23 ms). The changed code only runs when a
store lookup fails (none did here), so this is attributed to run-to-run variance. For comparison, two identical
5k origin-mixed stress steps with the same image measured p95 15.0 ms and 32.7 ms (results/stress/*-after-origin-mixed,
*-after2-origin-mixed). profile.sh does not drain the Kafka backlog between runs, which adds some variance.
