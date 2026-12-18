# S25LR · Simpler receiver tests and clearer ownership

**Refactoring · After S25C**. Read the
[architect's review](../../refactoring-archive.md#after-s25l) of 12 December 2026,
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

## Record

The [review after S25C](../../refactoring-archive.md#after-s25c) confirmed the
two planned items. At `91472c40`, DetachedReceiver creates the lifecycle,
clock, storage tables and publisher together for one entity type. Each
scenario still owns its arena, chooses its schema and supplies its failure
callbacks. The scratch fixture checks the same lock the receiver takes.

Compared with `be29f9f6`, a Roslyn check found the same 395 `Assert`
calls in order within each changed test file and the same 30 test method
names and attributes. All four final cleanup cases remain. The only engine
edit was a comment in EngineTestInputs. Its 426 C# tokens were unchanged.
No measured path changed, so the ARM64 comparison did not apply.

One independent review found no issues. The hardest part to follow was
the scratch allocation callback. The reviewer traced the lock it captures
through DetachedReceiver.Create to the lock used by ReceivedChanges.

The Debug build, full suite and format check passed on
Windows x64 before and after the change. The sample program ran through
all 18 examples both times. The final suite passed 5,253 tests
with 130 expected skips and no failures.
