# ADR-0003: ID generation — range allocation + keyed permutation, 7 Base62 characters

**Status:** accepted

## Requirements
- A new code for every successful non-alias create, even for a URL shortened before.
- Seven characters or fewer.
- Restart-safe and failover-safe.
- No collisions with aliases (shared namespace).
- Not trivially enumerable.

## Bit budget
- 7 Base62 characters = 62⁷ = **3,521,614,606,208** values ≈ 2^41.68 (asserted in `IdBudgetTests`).
- 6 characters = 56.8 × 10⁹, which is exhausted in about 4.5 years at the 400 creates/s average. Seven is the minimum
  that lasts.
- A 64-bit Snowflake ID needs 11 Base62 characters (also asserted in a test).

## Options compared

| | Range allocation *(chosen)* | Snowflake-style | Pre-generated pool |
|---|---|---|---|
| Code length | 7 (dense counter, permuted) | 11 for 64-bit. A 41-bit variant (30-bit seconds + 6-bit worker + 5-bit sequence) fits 7 chars but allows only 32 IDs/s per worker and lasts 34 years | 7 |
| Coordination | One SQL `UPDATE … RETURNING` per block of 1,000 IDs | None at runtime; worker-ID assignment needed | Claiming batches from a pool table |
| Clock dependency | **None** | Yes: clock skew or rollback causes duplicates or stalls | None |
| Worker-ID dependency | None | Yes: must be unique per live process (lease) | None |
| Restart safety | Unused part of a leased block is skipped, never reissued | Safe if worker IDs are not reused within a ms | Claimed-but-unused codes lost or returned |
| Exhaustion visibility | Exact (`slot_used_ratio` gauge) | Implicit (time) | Exact |
| Storage | One row per region slot | None | Billions of rows to pre-generate and track |
| Failure mode | SQL down ⇒ creation continues from the in-memory block (up to 1,000 IDs, prefetch at 20 %), then 503 | None | Pool empty ⇒ 503 |

## Decision
Range allocation (`PgIdAllocator`):
1. The 62⁷ space is split into **8 region slots** of 440,201,825,776 IDs (`IdSpace`). Each write region allocates
   only from its own slot, so two regions can never mint the same ID, even during split brain.
2. A host leases a block of `IdAllocation:BlockSize` (1,000) IDs with one atomic
   `UPDATE id_allocator SET next_id = next_id + 1000 WHERE slot = @slot AND next_id + 1000 <= slot_end RETURNING …`,
   and prefetches the next block when 20 % remains.
3. **Failover gap**: when a host sees a higher write-lease epoch than the slot row records, it advances that slot by
   `FailoverGap` (10⁸) once. Increments lost in an asynchronous Aurora failover therefore cannot be reissued after
   a failback.
4. `code = Base62(Feistel₆(id), pad to 7)`. The 6-round Feistel network on 42 bits uses cycle-walking back into
   [0, 62⁷), so it is a bijection and therefore collision-free (property-tested over 52k IDs incl. both ends of the
   space). Codes are always exactly 7 characters and consecutive IDs give unrelated codes. This is obfuscation, not
   cryptography. The key is part of the namespace and must not change after launch.
5. If the code equals a reserved word (case-insensitive, e.g. `healthz`, `metrics`, `openapi`), the allocator skips
   it and takes the next ID.
6. If the conditional insert loses (a custom alias already owns that 7-char key), the allocator takes the next ID.
   This is bounded by `Links:MaxGeneratedCodeAttempts` (5), then returns `503 code_generation_exhausted`.

## Capacity and exhaustion
- At the 400 creates/s average, one slot lasts about **35 years** (about 14 at a sustained 1,000/s peak). Five years
  of growth (63 × 10⁹ codes) uses 14.3 % of one slot.
- Unused reservations: at most `BlockSize` IDs per process restart, plus at most `FailoverGap` per epoch change.
  Neither matters at this scale.
- Alerting: `urlshortener.id_allocator.slot_used_ratio` > 0.7 (warning).
- Extension: unused slots 2–7 can be assigned to a region. Beyond that, move generated codes to 8 characters
  (62⁸ = 2.18 × 10¹⁴). 8-character codes cannot collide with 7-character ones, and aliases already allow lengths 4–32.
