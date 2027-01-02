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
  split ([Q82](../../open-questions-answered.md#q82-one-separator-rule-for-every-split-between-two-keys),
  with S25Q); the three terms of `IndexLeavesScenario` that F4 refused; the lifecycle
  (S25L).

## Record

The refactoring is `62759656` to `a31e1b69` on `8d24fea2`: one commit an entry, in the
order of the brief, then a change outside the entries, the fixes of the review, and the
fixes of the tests that timed out on a loaded machine, with the cause behind them. What
each entry became is in the [backlog](../../refactoring.md#architects-review-after-s25f-5-december-2026),
"S25FR verification". One coordinator session; its agents were one implementer, two narrow
reviewers and five investigators of the tests that timed out, all Opus 5.5 at high.

| Commit | Entry |
| --- | --- |
| `62759656` | F6. The catch in `RetiredMemory.TryTrimEmptyQueue` removed, the method folded into `Drain`; the throwing cases of `PublishedRetirementTrimTests`; the sentences of `arena-protocol.md` |
| `edca243d` | F7. The scenarios `s14-reserve-plan`, `s14-reserve-preflight`, `s14-reserve-verify`, `s14-standing-reserve` and `s24-managed-verify` removed, with their types and scripts |
| `900faccb` | F5. `StandaloneIndex` in `Engine.Tests/Engine/Indexes` |
| `93535a88` | F1. "The publishing thread" in 21 files of the engine and 8 files of `docs/design`, the two illustrated pages among them |
| `e7bb294b` | Outside the entries: one helper that starts the test application for one method |
| `447a4d2d` | Fixes of the review: four places of F1, the head of `StandaloneIndex` |
| `ff7a69a8` | Two sentences of the check of the fixes |
| `147b070c` | Outside the entries: each wait of the fixture of `SideAgreementTests` bounded on its own |
| `591cc84e` | Two comments of the review of that fix |
| `aea969a9` | Outside the entries: the commit of the large bitmap of `UpdateBitmapTests` bounded for its work |
| `456b0311` | The first form of this record |
| `a38212d6` | Outside the entries: the drain of the large reader backlog of `RetiredMemoryWorkerTests` bounded by its progress |
| `a3784259` | Outside the entries: the wait for each maintenance turn of `TextMetadataCapacityTests` bounded, not all the turns |
| `b872d51d` | Outside the entries: the open of the child of `ChildOfARunSplitTests` bounded for its load |
| `efffcb8d` | Outside the entries: the children of `CollectionShrinkPair` and `TypedOwnedCollectionTransferTests` wait beyond the bound, and the bound of the tests decides |
| `d4d5cd9b` | Outside the entries: the publication of the forwarded batch of `PublisherScratchTests` bounded for its work |
| `c1209670` | Outside the entries: the same bound for the first test of `PublisherScratchTests` |
| `70f95c19` | Outside the entries: one progress wait, `ProgressWait`, for the key pass and the drain of the worker |
| `25670d49` | Outside the entries: the tests that force a garbage collection run alone |
| `a31e1b69` | Outside the entries: no array of the value bound outlives its test |

**F6, the cases removed.** `PublishedRetirementTrimTests`, the theory
`A_failed_optional_trim_after_publication_leaves_the_node_able_to_write(useChild,
failAtTrim)` with the cases `(false, true)` and `(true, true)`, which threw through the
hook. Its cases `(false, false)` and `(true, false)` remain as
`An_optional_trim_after_publication_leaves_the_node_able_to_write(useChild)`, every
assertion unchanged; the hook stays and only observes.

**F7, where each figure is held.** The timed, preflight and verify modes ran at `dd519ba`
in S14 and could not run at the head: their diagnostic engine is built by copying
`ChurnLedger.cs`, which S25 removed, and by patching an anchor of `Arena.cs` that changed.
The planner chose removal over members of inspection on 7 December 2026.

- Held by tests, the figures of `s24-managed-verify`:
  - the charge, peak, native bytes, headroom and bytes by owner of each snapshot, equal
    to an independent inventory: `HeldInventory.ExpectAtRest` at each boundary of
    `HeldInventoryTests.While_a_reader_holds_the_old_primary_table_both_generations_are_charged_until_it_leaves`,
    `PrimaryTableBoundaryTests.The_insert_that_grows_a_primary_table_is_admitted_exactly_when_both_generations_fit`
    and `RefusedGrowthTests.A_write_needing_the_growth_a_refused_write_made_takes_no_new_charge_and_the_refused_data_stays_invisible`;
  - the bytes of the new table, the peak of both generations, the narrow limit and the
    refused growth: `PrimaryTableBoundaryTests`;
  - both generations charged while a reader holds the old one, and released after it
    leaves: `HeldInventoryTests`, the same test;
  - the delivery capacity: `DeliveryCapacityBudgetTests`.
- Not producible at the head since S25, named by no coming run:
  - the timings of `s14-standing-reserve` per lane, operation and outcome;
  - the census by field of its preflight and verify, with the event sequences of the
    diagnostic engine. The behavior their audits required is held by
    `StandingReserveTests` and the inventory tests;
  - of `s24-managed-verify`: the native grants unchanged across the growth; a refused
    insert admitted after a peer key is deleted; the process figures of each snapshot.

**Outside the entries.** `NothingHeldAfterCloseTests` failed at `8d24fea2`, in the run of
the listings below, where the test application ran as `dotnet <dll>`. It started
`Environment.ProcessPath` again for one test; through the runtime host that path is the
host, so no assembly was given. `HeadroomOnManyProcessorsTests` already handled that case.
By the owner's rule that a failing test is fixed before the merge, `e7bb294b` gives both
tests one helper, `TestApplication`, at the root of the engine test project, since its two
users are in different folders. The failure was reproduced before the fix and passes after
it, through the runtime host and through `dotnet test`. The planner accepted it in this
sprint as the removal of known duplication.

`SideAgreementTests` failed, all ten, in the suite at `93535a88`, which changes comments
only. Their fixture, `LoadedSides`, gave the load of 121,000 inserts one `TestWait.Bound`,
and the timer of its steps never stopped, so the managed work between two waits counted
against the next wait. The work takes 15 to 16 seconds at rest; beside a whole suite it
took 54 seconds and failed, and 47 seconds and passed. Two delays injected into a scratch
copy, one longer than the bound after the managed references load and one of 70 ms every
100 records of the load, each failed all ten tests before the fix. `147b070c` gives
each wait on the engine a bound of its own, from its start to its end: each insert of the
load, each write of a side and each settle. The work between the waits has none, since a
loaded machine only makes it slower. Both injected delays pass after the fix; no assertion
changed.

`UpdateBitmapTests.A_large_bitmap_uses_multiple_reply_frames_and_keeps_every_bit_in_request_order`
timed out once, after more than the minute of `TestWait.Bound`, in a suite at `900faccb`
that ran beside a second suite on purpose. Its commit forwards about 524,000 commands, the
fewest that take more than one reply frame. An investigator ran it at `8d24fea2` and at
`147b070c`: no failure in 165 runs of the test alone beside two suites, nor in six whole
suites beside up to three others. Instrumented inside a suite beside three others, the
commit took 45.3 s against 0.65 s at rest: the whole request crossed the relay within
1.1 s, the master worked until it replied, the thread pool was never starved, and the
process was paused by the garbage collector for 79% of the commit. That is honest
slowness, not a stall, so the premise of the test was wrong. Attempts to slow it as much
on purpose, with a small first generation of the collector and with one processor, did not
pass a minute, so that measurement stands as the reproduction. `aea969a9` gives the commit
a bound of three minutes of its own, with these figures beside it; no assertion changed.

**Eight more timeouts.** Under the load of that investigation, four whole suites at once
beside another project's builds, eight other tests timed out on the workstation: four at
`8d24fea2` and four at the sprint's code, none in a check on GitHub. By the owner's word
each was investigated for its cause, in the test or in the engine, and fixed in this
sprint. Three investigators found no defect of the engine: in each, the engine made steady
progress, and the test's bound covered work that takes seconds at rest and grows with the
slowdown of the test process. None failed again in repeated runs at rest and beside one
more suite. Each failure was reproduced by a delay injected into a scratch copy, each
passes after its fix with the delay kept, and a stall still fails after it.

| Test | What its bound covered | Fix |
| --- | --- | --- |
| `RetiredMemoryWorkerTests`, the large backlog | about 643 turns of the worker, one each 16 ms: 10.4 s at rest | the time since the last turn that reclaimed (`a38212d6`, `70f95c19`) |
| `TextMetadataCapacityTests`, two cases | 40,000 turns on the test's thread, at most 41 of them with work: 0.3 s at rest | the wait for the admission of each turn (`a3784259`) |
| `ChildOfARunSplitTests` | the open of a child that loads 19,000 roots into four indexes: 0.75 s at rest | five minutes of its own (`b872d51d`) |
| `CollectionShrinkTests`, `TypedOwnedCollectionTransferTests` | a child's default synchronization deadline of 10 s, against the rule of `TestWait`, for an apply of 50 ms at rest | the child waits beyond the bound, and the bound of the test decides (`efffcb8d`) |
| `PublisherScratchTests`, two tests | a forwarded batch of 5,000 moves: 0.9 s at rest | three minutes of their own (`d4d5cd9b`, `c1209670`) |

The cause behind the slowdown was found as well. The engine's test process, run alone,
stood paused by the garbage collector 50 to 72% of the time. The largest single share:
`BuilderCollectionAtCloseTests` forced 150 blocking full collections over a live heap of
about 0.9 GB, about 0.4 s each, while about 20 classes ran beside it, and the process stood
paused 89% of the time for about 70 s. `25670d49` puts the 17 classes that force a
collection into a test collection of their own that runs alone; in a whole run they took
23 s at the end and overlapped no other test. `a31e1b69` lets the 268 MB array of
`ValueBoundTests` go with its test instead of with the process. The engine itself holds at
most a few MB of managed memory. What remains is under [Open](#open).

**Tests.** No assertion, expected value or test was changed or removed, apart from the
two cases of F6; the fixes of tests change bounds, the options of children and test
collections. The reviewer counted `[Fact]` 1,763 and 1,763, `[Theory]` 623 and 623,
`InlineData` 1,540 and 1,538, `Skip =` 17 and 17. Assertion lines that F5 changed reach
the same arena as `parts.Item`. Each suite ran in Debug on the workstation (Windows x64),
each revision from a tree of its own, after the Debug build and the format check:

| Revision | Tests | Passed | Skipped | Failed |
| --- | ---: | ---: | ---: | ---: |
| `8d24fea2`, the parent | 5,316 | 5,186 | 130 | 0 |
| `62759656` | 5,314 | 5,184 | 130 | 0 |
| `edca243d` | 5,314 | 5,184 | 130 | 0 |
| `900faccb` | 5,314 | 5,184 | 130 | 0 |
| `93535a88` | 5,314 | 5,174 | 130 | 10 |
| `e7bb294b` | 5,314 | 5,184 | 130 | 0 |
| `aea969a9` | 5,314 | 5,184 | 130 | 0 |
| `a31e1b69`, the head | 5,314 | 5,184 | 130 | 0 |

`447a4d2d`, `ff7a69a8`, `591cc84e` and `456b0311` change comments and documents only; the
head covers them and the fixes of tests. The samples run to the end at the head.

The parent skips the same 130. In Debug that includes `WriteUnitBaseTests`, which runs
only in an optimized build; the checks of the pull request build in Release and skip 129,
and the arm64 check, which turns on the ordering stress, skips 128.

**JIT listings.** Taken on the workstation at full optimization
(`DOTNET_TieredCompilation=0`), each build from its own tree in Release, the test
application's own executable as the driver. Both sides ran the same tests: those of
`Engine.Protection` and `Engine.Maintenance`, without the two classes that start a
process of their own or throw through the hook. Two runs of the parent gave identical
listings.

- F6 against `8d24fea2`: 69 methods identical, 8 different.
- Two of the 8, `ReceivedChanges..ctor` and `WriteCoordinator.SubmitBatchAsync`, differ
  only by the check that a class's statics are initialized. That follows the order in
  which methods are compiled, not the source.
- The other 6 are F6's own effect: without the `try`, the trim can be inlined.
  - `RetiredMemory.AfterWrite`, at every publication on a master and on a child: 131 to
    91 bytes, 3 calls to 1. It calls `Drain` at a look instead of inlining it, one more
    call each look and none between looks.
  - `Drain`: 176 bytes, 4 calls, with the trim inlined.
  - Where `TryTrimEmptyQueue` was called (162 bytes, 3 calls, gone), the trim is now
    inlined on the branch that trims the empty queue:
    - `WriteCoordinator.Prepare`: 617 to 691 bytes;
    - `ReceivedChanges.Apply`: 1,382 to 1,482;
    - `RetiredMemory.DrainStep`: 688 to 764.

**Measured.** No start of the machine of its own. The listings of measured paths changed,
so three lines run in the start of the machine of S25L, against `8d24fea2`:
`write-callers` and `index-writes` at 0 indexes for the master's drain, and
`child-under-writes` for a child's apply. They are written in the [brief of S25L](s25l.md).

**Review.** One narrow reviewer for the entries, and one for the fix of the fixture, with
the same question.

| Round | Head | P1 | P2 | P3 | Closed by |
| --- | --- | ---: | ---: | ---: | --- |
| 1 | `e7bb294b` | 0 | 0 | 1 | `447a4d2d` |
| Check of the fixes | `447a4d2d` | 0 | 0 | 0 | — |
| The fix of the fixture | `147b070c` | 0 | 0 | 0 | — |

- **Round 1.** Answer: simpler to read, every guarantee checked still held.
  - Taken, the P3: F1 had left "writer" for the publishing thread in `NodeWriter`, in
    `storage-and-maintenance.md` (a document the review named) and in
    `milestone-1-engine-contract.md`.
  - Taken, one P4: the head of `StandaloneIndex` now says that five of its eleven
    set-ups keep their roots in the arena of the index and leave the second arena empty.
  - Not taken: an optional second arena, which would add an option; a rename of `Item`,
    a matter of taste spread over eleven files; "writer-owned reserve" in
    `architecture.md`, which the review did not name.
- **Check of the fixes.** Every fix closed its finding and none added a finding. Two
  P4s of wording in the same documents were taken in `ff7a69a8`.
- **The fix of the fixture.** Answer: simpler to read; the open, each insert of the load,
  each write and each settle are each bounded, no wait is left without a bound, and every
  source of cancellation is disposed. Two P4s of its comments were taken in `591cc84e`:
  in the load the bound runs from one record taken to the next, and each insert is bounded
  on its own only because `EngineSide.LoadAsync` takes one record per insert.
- **The fixes of the eight tests** came after the three rounds the process allows. The
  coordinator read their diff against the investigators' findings: each bound still fails
  a hang, and no assertion changed.
- **Hardest to follow**, by the reviewer's word: which arena the counters of a test with
  `StandaloneIndex` cover, since five of its eleven set-ups keep their roots in the arena
  of the index.

## Open

- No architect's review follows, by the brief.
- For the planner to place, from the investigation of the pauses of the engine's test
  process, none of them a failing test:
  - The steady share, 30 to 40% of the time paused while about 20 classes run in
    parallel under the workstation collector, comes from ordinary collections, not from
    the size of the heap. A first generation of 64 MB took about 10 points off; the
    server collector about 20, but one of its two runs ended at 32 s with no message.
  - `GeneratedRecords`, the reference fixture of the measurement program, keeps all three
    forms of the fixture, about 0.35 GB, for the life of the process; the text of
    `ValueBound`, 179 MB, is kept the same way, on purpose, for its 13 users.
  - The load of `LoadedSides` takes 674 s inside the whole engine suite in Debug, against
    15 s alone: the long pole of the suite, in time of the processor, not of the collector.
  - Other tests whose `TestWait.Bound` covers work of seconds rather than a wait that can
    hang share the pattern of the eight; none of them has failed.
- What the sprint found outside its entries and did not take is listed for the planner in
  the [backlog](../../refactoring.md#architects-review-after-s25f-5-december-2026), "S25FR
  verification".
