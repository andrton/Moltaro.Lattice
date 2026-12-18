# S25KR · Queued write tests and batch delete validation

**Refactoring after S25K.** The planner and the new coordinator took
both items from the [independent review](../../refactoring-archive.md#after-s25k)
of `af0547d0`. Keep every public signature, behavior and test assertion.

- Control delivery time in all eight queued write cases. Keep sender
  admission held and advance time only in the two expiry cases. Keep
  the real bounds on the test waits. Run all eight under ordering stress.
- Keep the single null check in `FieldValues.NormalizeKey`. Resolve the
  class or name before checking the key. Both routes must still throw
  `ArgumentNullException` for `key` before admitting a delete.
- Run the full suite, format check and samples before and after. Compare
  the [five-part delete](s25k.md#independent-checks-and-first-review) on both
  builds. Require the same 12,536-byte charge, full release on disposal
  and no admission one byte short. After 256 warm-ups, compare allocations on the
  calling thread across three windows of 1,024 fresh batches. Each adds
  one delete by name and is disposed. Require equal allocations in each window.

## Record

`cc2a3aa2` changes the clock and the branch that selects expiry in
`ExpectQueuedWriteAsync`. All 59 assertion lines and the signatures of
all 19 test methods are unchanged. With `LATTICE_ORDERING_STRESS=1`,
the eight cases passed in each of three fresh Windows x64 processes.

The private `WriteBatch.Delete` now passes the normalized key straight
to `Add`. Both ways of specifying an entity and both revision overloads
still resolve its type first. `CompositeAccessTests` checks the exception
and parameter name by class and by name.

On `af0547d0` and `cc2a3aa2`, the same five-part key used one
2,049-character string twice. Both builds charged 12,536 bytes,
returned the charge on disposal and refused the delete with one byte
too little without keeping the member or its charge. All six windows
allocated 1,138,688 bytes each, or 1,112 bytes per batch. These checks
measure batch construction and disposal. They make no throughput claim.

One independent review checked the two changes and the measurement
inputs and results. No findings. The hardest part was tracing expiry
of a queued write. The sender has taken the first request. When
that request expires, the connection closes and the queue drains.
The queued request still checks for close or fault before cancellation.

Before and after, Windows x64 Release on .NET 10.0.16 built without
warnings and passed format verification. Both full runs passed 5,612
tests with the same 129 skips. The full runs used the default setting
for ordering stress. All 19 samples ran both times, with the expected
stop in Identity.

Closed on 13 December 2026. [Pause here](../stages.md#completing-s25)
until the owner approves further work.
