# S25KR · Queued write tests and batch delete validation

**Refactoring after S25K.** The planner and the new coordinator took
both items from the [independent review](../../refactoring.md#after-s25k)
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
  and no admission one byte short. After 256 warm-ups, compare current-thread allocations across
  three windows of 1,024 fresh batches. Each adds one delete by name
  and is disposed. Require equal allocations in each window.
