# S25FR · Refactoring after S25F

**Track:** refactoring · **Needs:** S25F · **Before:** S25L

The entries of the [architect's review after S25F](../../refactoring.md#architects-review-after-s25f-5-december-2026)
that the small fixes after S25F left open: F1 in part, F5, F6 and F7. The owner stopped
the work after S25F on 5 December 2026 and resumed it on 7 December 2026, with this
sprint first.

- **Goal.** The engine's comments and documents call the thread that holds the lock of
  the writes the publishing thread, as `AGENTS.md` does. One index opened by its parts is
  set up in one place in the engine's tests. A catch for a failure that nothing can raise
  goes with the hook that raised it. No scenario of the measurement program reads the
  engine's private fields by name. Nothing the code guarantees and no measured figure
  changes.
- **Contract.** None.
- **To read.** The [architect's review after S25F](../../refactoring.md#architects-review-after-s25f-5-december-2026),
  with the planner's answers to its questions;
  [the architect's review](../../process.md#the-architects-review);
  [arena protocol](../../../design/arena-protocol.md), the retirement of replaced
  arrays.
- **Entries, in order, one commit each.**
  1. **F6.** The catch of `OutOfMemoryException` in `RetiredMemory.TryTrimEmptyQueue`,
     the test hook `BeforePublishedRetiredTrim` with the cases of
     `PublishedRetirementTrimTests` that throw through it, and the sentences of
     `arena-protocol.md` that describe the allocation, removed together.
  2. **F7.** The scenario `standing-reserve` of the measurement program, with
     `StandingReserveInventory` and `ManagedPeakWitness`: removed if the engine's tests
     or the memory gate already hold each figure it prints, which the commit message
     lists with where each is held; otherwise its inventory reads named internal members
     of inspection, as the tests have done since S24BR.
  3. **F5.** One small type in `Engine.Tests/Engine/Indexes` that opens the two
     `RootArena`s, the `RetiredMemory` and the `SecondaryIndex` and disposes of them,
     used by the nine set-ups the review names; each set-up keeps its own policy of
     reservation.
  4. **F1, "the writer".** "The publishing thread", or the prefix "Under the lock of the
     writes:", in the comments, test names and documents the review names. "Writer"
     stays where it names an object (`RootWriter`, `NodeWriter`, "a second active
     writer"), and the decision records stay as accepted. `epoch-protection.html` and
     `write-path.html` are rebuilt if their sources change, and `docs/design/index.html`
     if its source does. Last, since comments never ride in a commit that moves code.
- **Acceptance.** The rules of a refactoring sprint in the
  [development process](../../process.md#the-architects-review): no assertion changes,
  and the suite and the format check pass before and after. The number of tests and of
  skips stays, except the throwing cases of F6, which go with the code they test, as
  `AGENTS.md` asks of old code; the record names each case removed. Each entry shows
  unchanged what its row of the review names. F6 is on the write path: the JIT listings of
  `TryTrimEmptyQueue` and of its callers are compared on the workstation.
- **Measured.** No start of the machine of its own. Where a listing of a measured path
  changes, that path gets a line in the start of the machine of S25L, against the parent
  of this sprint, and does not fall.
- **After it.** No architect's review of its own: its entries are the architect's, and
  the review after S25L reads them with S25L.
- **Out of scope.** Any change of behavior or of a charge; one separator rule for every
  split ([Q82](../../open-questions.md#q82-one-separator-rule-for-every-split-between-two-keys),
  with S25Q); the three terms of `IndexLeavesScenario` that F4 refused; the lifecycle
  (S25L).
