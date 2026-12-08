Analytics correctness under failures (scripts/bench/analytics_correctness.sh 200000 5000 2). Verdict: verdict.txt.
- Kill points (log.txt): the workers were SIGKILLed when 113,394 and 188,394 of 200,000 events were persisted. The
  targets were 25 % / 60 %; the poll loop (docker exec + psql) overshot the first one. Each kill discards
  uncommitted offsets, so those batches were redelivered to the restarted workers.
- The replay re-published all 200,000 events with identical event ids, codes and visitors.
- checks.csv: raw rows, hourly sum and every dimension sum equal exactly 200,000 after the kills and after the
  replay; 0 codes whose hourly total differs from their raw count; the md5 over all HyperLogLog sketches is identical
  before and after the replay (idempotent merge).
