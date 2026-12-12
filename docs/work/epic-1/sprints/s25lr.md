# S25LR · Simpler receiver tests and clearer ownership

**Refactoring · After S25C**. Read the
[architect's review](../../refactoring.md#after-s25l) of 12 December 2026,
[S25FR](s25fr.md#open) and [S25L](s25l.md#open).

- **Goal.** Leave one way to assemble a detached receiver for tests before
  composite keys arrive. Keep the arena and scenario-specific inputs with the test.
- **Contract.** No behavior, assertion or public API changes. Share only the
  setup common to PartialCatchUpTests, ReceivedCollectionTests and
  ReceivedScratchFixture in the engine tests. Correct the cleanup and publishing
  comments named in the review. Recheck unused forwarding state after S25C.
  Delete only redundant state whose absence leaves every transition unchanged.
- **Acceptance.** Compare all assertions and run the complete suite and format
  check before and after. Keep the four final cleanup cases. If production
  forwarding changes, repeat S25C's ARM64 comparison against this sprint's
  parent. Keep the simpler version only with no measured regression.
- **Outside.** No changes to layout, epochs, GC, queue behavior or time limits.
