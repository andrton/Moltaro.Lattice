# Refactoring backlog

What the architect's review and the reviews of understandability have named, and the P3
findings a review left after its last round, kept in one place until a refactoring sprint
carries it out. The [development process](process.md)
says how an entry gets here and how it leaves. An entry that is done or refused moves,
unchanged, to the [refactoring archive](refactoring-archive.md); this backlog holds what is
still open, taken or joined to a sprint not yet done.

An entry changes no behavior and no assertion of a test. KISS holds for a refactoring as
for any change: an entry that adds a type or a level of indirection has to remove more
than it adds, and it is always a balance.

**Status of an entry:** *open* — not yet gone through by the planner and the coordinator;
*taken (S13R)* — goes into that refactoring sprint; *joined (Sxx)* — done with a sprint
that changes the same code; *refused* — with its reason; *done* — with the commit.

Line numbers are those of `main` at `e7b6e0e`, in `src/Moltaro.Lattice.Engine` unless a
path says otherwise.

## Left by S43, 2 January 2027

- **B35, joined to the first series of [S44](epic-1/sprints/s44.md) on the rented machine; a measurement.** Some lines of an ordinary index came out slower than before S43 and no cause was found for the rest; the
  [record](epic-1/sprints/s43.md#record-of-part-1) has the figures. Whoever next changes the publication of a write or the step of a search measures them again:
  one caller that replaces, in `write-callers`, in `index-writes`, where it costs most without any index, and in `unique-writes`; 4 callers that replace users with a
  String version, in `write-callers`; the condition on a second index that keeps 1 of 10 and 1 of 100 matches, in `index-search-conditions`; the ranges of 100 entries
  over distinct Int64 keys, in `index-search`. One build differs by 3 to 5 % from process to process, so one figure for a process is compared, and for a replace
  windows of the same form, which the bytes of a write tell apart. To look at first: `PreparedChange` holds a reference more, `Members`, and the publication tests
  `_overMembers` at each of its steps.

- **B36, taken ([S43R](epic-1/sprints/s43r.md)); tests, not a refactoring.** Seven classes of the breaker are worth keeping as short tests; no fault stands behind them now:
  `DeletesNearTheLimitProbes` (random writes near the memory limit, where no single delete may be refused),
  `MembersUnderEveryWriterProbes` (searches beside several writers and compaction, on a master and a child that loads again),
  `GrowingMembersProbes` (a collection in every form) and `EqualSpellingsProbes`. They are on the branch `probes/s43-breaker`. The first found a fault that no test of
  the product had seen. Three more are on the branch `probes/s43-breaker-2`: `BeginningsProbes` (searches, conditions and counts by the beginning of a text against a
  model), `CountsBesideWritersProbes` and `WhatACountHoldsProbes`. Wanted: a case of each that runs in a few seconds, or the name of the test that has it. The branches go then.

## Found in S34R, 2 January 2027

- **B38, open; not a refactoring.** What a want of memory can still do to an end. Since S34R a close that cannot wait for one of its steps ends there
  (`EngineDatabase.FreeAfterOperationsAsync`). These five places do not follow that rule. Older than S34G, by reading; not seen in a run.
  - A checkpoint that cannot wait for its own copying ends while the copying goes on, and the close frees the arena under it. The same when
    `Checkpoint.SaveAtCloseAsync` cannot wait for the last save. The direction: once the checkpoints are over, refuse `EnterForCheckpoint` and take
    the mark of the reads again, so that the arena depends on none of these waits.
  - When the close cannot begin to stop the listener, it goes on and lets the store go, while the connections stand. The children still hear from
    the closed master and answer reads as current, and another master can open the store and write. The direction: this ends the close too, so that
    the store stays.
  - When `DurableStore.EndAsync` cannot wait for the turn, its place in the queue is given the turn later and never leaves it. The next
    `EndAsync` waits for ever, and a close with it.
  - When `Follower.FollowAsync` fails before its `try`, nobody closes the link to the master or ends its sender, also not the close.
  - When the first call of `CloseAsync` fails after it has set `_closed`, or the failure cannot be given to that task, every later close waits for ever.
- **B39, taken; not a refactoring.** A step of the maintenance that fails halfway has to fault the instance, since it can have changed text storage or freed
  part of a root, and no later holder can resume its work. `WriteCoordinator.FaultMaintenance` makes the action it returns before it marks the fault: the
  compiler allocates what the action captures at the head of the method. Where the step failed for want of memory, that allocation most likely
  fails too. The fault is then never marked, and the instance stays `Ready` and answers from storage that may be damaged. On either role and in
  either mode; older than S34G, by reading. The mend, a change of its own on the light track: under the lock of the writes the mark alone, which allocates
  nothing; after the lock the rest, through a member as plain as `FaultStore`, which takes the lock again. Who writes or
  commits looks at the mark first. A checkpoint in progress and the capture for the children do not, but touch only managed state; the mend goes
  through every holder of that lock. The returned action goes.

## Found in S34G, 2 January 2027

From the random plays of the breaker and the planner's reading of `Writes/StoreRecovery` and `Writes/DurableStore.Recovery.cs`.

- **B37, open; not a refactoring.** A master can become Faulted with "The store could not be reached within the storage recovery wait" and name no cause,
  although the engine had one. The silence of the store goes on over the end of a window, and a failure heard in the window before is forgotten
  (`StoreRecovery.Reason`). Shown by a test with a wait of 200 and of 250 ms, on `65a1629b` as well. With the default of 30 s, by reading: a commit is not
  confirmed once, and its window begins; a second later the server goes away, and every question of the next 29 s fails with a cause; the window ends as
  "not confirming", because of that one answer; the silence ends in the first pause of the next window. A failover of a server with a synchronous standby
  can look like that, and the cause is what an operator asks for first. The direction: the silence keeps the last failure beside the moment it began, and
  the end of the store names it.

## Architect's review after S34F, 2 January 2027

Architectural review of what was built since 18 December 2026, at `65a1629b`, by reading. The system has stayed manageable: the new
parts each have one job and one owner. It is worst where a Durable master begins and ends. What it found sound and what was refused
is in the [archive](refactoring-archive.md#architects-review-after-s34f-2-january-2027); what it said of the older entries stands with each of them. The
faults it met are mended by [S34G](epic-1/sprints/s34g.md). Paths are in `src/Moltaro.Lattice.Engine/Engine`.

- **B32, joined to [S44](epic-1/sprints/s44.md), its first commit.** The engine takes what is not Durable for MemoryOnly (`WriteCoordinator`) or asks whether a
  provider is there (`EngineDatabase`); only the options refuse an unknown mode. A third mode let in there would open as MemoryOnly and accept
  writes. A `switch` where a master opens, and a coordinator that is told what it has.
- **B33, taken ([S43R](epic-1/sprints/s43r.md)).** Two comments of `WriteCoordinator.cs` point to sections that are gone, and `Locks/MasterLockConnection` no longer says by its name that it also
  counts the unsettled writes of a child. A name that says it, and why one lock serves both. Moving the count to a type of its own is refused: it
  needs the same lock.
- **B34, joined to the next change of CI.** A test whose node never closes stops the run until the 45 minutes of the job are up, and nothing names it. The runner can name a
  long running test, or write a dump when it hangs; neither was tried.

**[S43R](epic-1/sprints/s43r.md)** is the short refactoring sprint after [S43](epic-1/sprints/s43.md), which changes the same folders: B13, B14, B16, B17, B21, B23 and B33, one commit series each. B13 is on
the path of a read: the listing of `EntityTable.Step` is compared in the sprint, and the lines of `index-search` in the first series of S44, as [Order](#order) says.

## Found in S34D, 29 December 2026

For the architect's review, from the planner.

- **B26, open; not a refactoring.** *(The structure allows it: telling a caller and letting go are two moments since S34D. A write already sent has no deadline yet.)* A child whose write waits for longer than its own `SlowPeerTimeout` ends its link and connects again, and
  its advisory locks go with the link. While the synchronous standby of the store is away, that can now go on for hours, since the master
  stays Ready ([S34D](epic-1/sprints/s34d.md), part 2). With the defaults the child gives up after 30 seconds, and its master answers after up
  to 35. To decide: whether the locks of a child should outlast such a time, for instance by a master that answers a forwarded write before
  the child gives it up. The request already names the time the child has left (`ForwardEncoding.WriteTimeLeft`).

## Found in S34, part 2, 24 December 2026

Named by the implementer of [S34, part 2](epic-1/sprints/s34.md#record) as the places hardest to follow. Paths are in
`src/Moltaro.Lattice.PostgreSql`.

- **B23, taken ([S43R](epic-1/sprints/s43r.md)).** `LatticePostgreSqlProvider.ReopenAsync` is right only by the order of its statements: the stored catalog is
  checked before the number of the leadership advances, so that a refused open changes nothing, and the head is read in a
  statement after that advance, which waits for an earlier master. Each step gives its own reason, spread over 140 lines
  of SQL; no place states the order as a whole. Since [S34D](epic-1/sprints/s34d.md) the transactions of an open are spread over two
  methods too: `OpenAsync` sends the BEGIN and the last COMMIT, `ReopenAsync` a COMMIT and a BEGIN between them, and the first of
  the two transactions protects nothing. Plainer, for as many round trips: the small commit as one statement of its own, and the BEGIN
  only before what has to be one transaction. Named by the last review of that sprint; not tried.

## Found in S34B, 23 December 2026

Found by the implementer, the reviews and the breaker of [S34B](epic-1/sprints/s34b.md), outside its
brief. Paths are in `src/Moltaro.Lattice.Engine/Engine` unless a path says otherwise.

- **B19, open; not a refactoring.** *(Hard on today's structure: each mode keeps its attempts in a registry of its own.)* A MemoryOnly master runs `OperationSubmitting` before it admits the
  new ID, a Durable master after it has registered the attempt, so two rare cases differ between them;
  either way the write executes at most once, and the documentation of `OperationSubmitting` names both.
  A repeat of the ID made inside a callback that then throws executes as the write on MemoryOnly and
  joins it, failing with the callback's exception, on Durable. A callback that outlasts the window of
  its new ID gets the write refused as expired on MemoryOnly and executed on Durable. Registering
  before the callback on MemoryOnly as well, sharing one `Submit` with Durable in
  `Writes/WriteCoordinator.Admission.cs`, is about 60 lines, and a receipt ended before its write
  started is then either `Pending` without an outcome or needs a removal from the middle of the age
  list of `OperationReceipts`, which today only retirement shortens from its oldest end.
- **B20, open; not a refactoring.** *(Easy for a `LatticeException`, handed on in one place, `Writes/OperationAnswer`; an exception of the application cannot be copied.)* A repeat that joins a refused attempt rethrows the very exception object of the
  original caller, so the original's stack trace shows the joiner's frames, and both callers share
  one mutable object.
- **B21, taken ([S43R](epic-1/sprints/s43r.md)); 27 files by now.** `Tick = TimeSpan.FromTicks(1)` is declared in sixteen files of
  `src/Moltaro.Lattice.Engine.Tests`, for example `Replication/Forwarding/ForwardingDeadline.cs`,
  `Locks/LockDeadlineTests.cs` and `Replication/Delivery/DeliveryDeadlineTests.cs`; one shared place
  would serve them all.

## Found in S33E, 22 December 2026

Found by the reviews of [S33E](epic-1/sprints/s33e.md), outside its brief. Paths are in
`src/Moltaro.Lattice.Engine` unless a path says otherwise.

- **B14, taken ([S43R](epic-1/sprints/s43r.md)).** Since S33E the field `RootEntry.StoredRootId` numbers every lifetime in insert order in
  every mode, and an enumeration skips by it; only a Durable master stores it. A name for what it holds,
  the number of the lifetime, would read plainly at both its users: `RootTable`, `Journal`,
  `DurableRecovery`, `Checkpoint` and `DurableStore.LastRootId` on one side, `EntityPass` and
  `EntityTable.TryReadNext` on the other.
- **B16, taken ([S43R](epic-1/sprints/s43r.md)).** `PublicationAtEachTake` at the root of `src/Moltaro.Lattice.Engine.Tests/Engine` is
  named for its mechanism; a name for what it does for a test (it lets a writer publish once at each
  take of a read's protection) would say why a test uses it.
- **B17, taken ([S43R](epic-1/sprints/s43r.md)), with a fifth copy in `src/Moltaro.Lattice.TestNode/Program.cs`.** `TestSupport/Persistence/DurableSchema.Item` builds a record of the Durable test schema since
  S33E; older inline copies of it remain in `src/Moltaro.Lattice.PostgreSql.Tests/Failures/FailureMaster.cs`,
  `src/Moltaro.Lattice.Engine.Tests/Persistence/DurableIsolationTests.cs`,
  `src/Moltaro.Lattice.Engine.Tests/Storage/Probes/JournalPartitionProbes.cs` and
  `src/Moltaro.Lattice.TestSupport/Persistence/DurableNaming.cs`.
## Found in S33C, 21 December 2026

Found by the implementer and the reviewer of [S33C](epic-1/sprints/s33c.md), outside its brief.
Paths are in `src/Moltaro.Lattice.Engine`, lines at `b5f31376`.

- **B13, taken ([S43R](epic-1/sprints/s43r.md)).** *(No search and no enumeration passes a token any more, and 22 signatures still carry one; `TakeEntry` and `Enter` keep theirs for a capture and the checkpoint.)* Since S33F, part 5 no read and no enumeration of the contract is asynchronous,
  yet comments still speak of the token of an asynchronous read or enumeration:
  `Engine/Entities/EntityTable.cs` about lines 395 and 940, `Engine/Protection/ReadEpochs.cs`
  about line 112, `Engine/Sets/SetOperations.cs` about line 134, and two sentences of
  [exception X6](exceptions.md#x6-waits-inside-the-engine-that-have-no-timeout). Which callers
  still pass a token to `ReadEpochs.Enter`, `EntityTable.TakeEntry` and `SetOperations.Next`
  decides whether a parameter goes with its comment: the capture of a child's load still passes
  one to `Enter`.

## Review of 18 December 2026

From the independent review of `0730040f`, part "architecture, code health and tests"
([decisions](epic-1/decisions.md#the-review-of-18-december-2026)). Paths are in
`src/Moltaro.Lattice.Engine/Engine`.

- **B8, refused as a refactoring on 2 January 2027, open as an exception.** *(Passing the parts singly only lengthens constructors. What stays is a departure from principle 11, which needs the owner's approval and an entry in the [exceptions](exceptions.md).)* The folders reach each
  other through the root namespace: `DatabaseParts` names Writes, Entities and
  Protection, `OpenInstance` names Sets and Child, and Writes, Maintenance and Persistence take the whole bag;
  `Sets/SetOperations` holds `EngineDatabase`. `FolderDirectionTests` drops every edge
  between a namespace and its ancestors, so it does not see these cycles, while
  `AGENTS.md` allows only the entry point to call into its sub-folders. The parts each
  folder uses are passed to it, and then the test is made exact; a change of a test's
  assertion is not a refactoring, so the test's change is a sprint's.

## After S29

Independent architectural review of `706b2949`, 15 December 2026. Paths are in
`src/Moltaro.Lattice.Engine/Engine` unless another path is given. Sound on
inspection: `Persistence` depends on `Writes` and never the reverse, the provider
references only the contract, `BaseRuns` hands each run to one owner at a time, a
failed checkpoint gives back what it took, the provider sorts driver errors once
per connection, and the checkpoint and capture copies keep their own formats on
purpose. S33 and S34 code was barely touched.

The rest of this review is in the [archive](refactoring-archive.md#after-s29).

- **A7, joined to [S44](epic-1/sprints/s44.md), part 1, whose load is the third that places roots in runs. The child moves onto it with the [parallel placement follow-up](epic-1/sprints/s29.md#follow-up).**
  Master recovery uses `Child.Loading` (`ChildLoad.PresizeIndexes`, `ReceivedKey`,
  `TransactionKeys`). When a child's load moves into runs, the shared placer goes to
  `Engine/Loading`; moved alone now it would only move files.

## After S25N

Architect's review at `97cbaeb8`, 12 December 2026. No separate
refactoring sprint. The cursor lock, retained history, reply order and
withdrawal of queued writes each still serve a distinct purpose.

The rest of this review is in the [archive](refactoring-archive.md#after-s25n).

- **Joined to [S33](epic-1/sprints/s33.md).** When changing capture
  admission, remove the extra writes lock argument and field from
  `Children/Capture`. Its only caller in `EngineDatabase` already passes
  that lock to `DeliveryTail`. Use `Tail.Writes` as `ChildConnection` does.
  Keep registration atomic, take the writes lock before the cursor lock
  and reset revoked connections outside both. Check active captures,
  concurrent writes during registration, delivery deadlines and release
  of history. Compare write throughput, read p99 and retained capacity.

## Architect's review after S25F, 5 December 2026

A read-only review at `611d2817`, after S25F merged. Line numbers are those of `611d2817`,
in `src/Moltaro.Lattice.Engine` unless a path says otherwise. The owner stopped the work
after S25F on 5 December 2026, except small fixes: the small entries are done in the pull
request of the small fixes after S25F, and the rest wait for a refactoring sprint after
S25F when he resumes the work.

The rest of this review is in the [archive](refactoring-archive.md#architects-review-after-s25f-5-december-2026).

- **Not taken, for the planner to place.** The comments of `BeforeCloseRetiredTrim`,
  `RetiredMemory.DrainAtClose` and `FinalNativeCleanupTests` still say that the final
  trim allocates, which it no longer does. Comments of the engine's tests still say "the
  writer" for the publishing thread; F1 named their names, not their comments.

## Order

The order of the refactoring sprints S13R to S24 is in the
[archive](refactoring-archive.md#order). Two of its rules hold for every refactoring sprint:

- Comments never ride in a commit that moves code.

**Found by the first start of S15, part 1, 21 November 2026, for every refactoring
sprint.** E7 of S14R, part 1 cost an insert and a delete of an index with a String part 4
to 8 %, because a `stackalloc` beside a loop took `NodeStorage.Retire` out of tiering and
out of the inlining into its callers, which no reading of the source shows. So a change of
a refactoring sprint on the read or the write path is checked by the JIT listing of its
callers, not only of the changed method, and a refactoring sprint that touches those paths
gets a line in the next start of the machine. A change that makes
`EntityTable.Step` shorter or longer is checked by the listing of `Step` itself as well:
it is compiled at full optimization on its first call, its budget for inlining follows its
size, and S15R saw it stop inlining two members after it shrank.

## Review of understandability, 18 November 2026

The rest of this review is in the [archive](refactoring-archive.md#review-of-understandability-18-november-2026).

### Names

| # | What | The simpler form | Status |
| --- | --- | --- | --- |
| N3 | `Storage` (the arena and the root layout) beside "the storage step", `ICommitStorage`, `MemoryOnlyStorage` (durability) | Decide one word for each of the two | done in part (S14R, part 2): "storage" is the form of the entities in memory, and "persistence" what makes a write durable, the contract's own word (`LatticePersistenceModeEnum`): `IPersistence`, `MemoryOnlyPersistence` and the persistence step in the engine, the measurement program, `TestSupport` and `docs/design`. The [S27 contract](epic-1/sprints/s27.md#public-contract-for-review) replaced `StorageConnectionString` with `LatticeDatabaseOptions.PersistenceProvider` and uses "persistence" in the public API. The rest done (S15R, 61b647e, 5f96523, bee8693): the message of `IndeterminateOutcome` says "persistence step", and so do the comments and the names of the tests. Left: about fifteen string literals of tests that say "storage step", assertion messages, the text of an injected `IOException` and a value `TallyTests` stores, since they are data of a test; for the next sprint that touches those tests |

### Comments

| # | What | The simpler form | Status |
| --- | --- | --- | --- |
| C1 | About 380 lines in 94 files cite a sprint, a question, a "brief", a decision of the planner or an exception by its number (for example `WriteCoordinator.cs` 111–113: three citations and no content; `EngineDatabase.cs` 48, 70–72) | A comment states the rule and its reason in its own words. A reference to a decision record by its file is welcome; a sprint number, a date or "the planner's point 4" is not. A convention for `AGENTS.md`, then one pass over the engine | done (6376dfd) for the files S13R touched and the files of S13; the other files as later sprints touch them, never one sweep |
| C2 | Class headers open with where a rule came from, and several are the length of a document (`WriteCoordinator.cs` 9–198, `EngineDatabase.cs` 27–153, `EntityTable.cs` 116 lines, `WriteExecutor.cs` 105) | A header says first what the type is for and its common path, in about fifteen lines; the history of measurements leaves the code for the document that owns it | partly done (6376dfd): the heads open with what the type is for and one block of history moved to `docs/design/write-path.md`, but they are not short — `WriteCoordinator` 170 lines, `EngineDatabase` 124, `EntityTable` 101, `WriteExecutor` 89. The rest goes with the entries that restructure each type: U6 and A3 (`EngineDatabase`), A9 and U1 (`WriteCoordinator`), A6 (`EntityTable`), A2 (`WriteExecutor`) |

## Architect's review after S14, 19 November 2026

The rest of this review is in the [archive](refactoring-archive.md#architects-review-after-s14-19-november-2026).

| # | Place | What is wrong | The simpler form | What must be shown unchanged | Status |
| --- | --- | --- | --- | --- | --- |
| E7 | `Storage/Ordered/NodeStorage.cs` 21–85; `IndexLayout.SharedTexts` 278–306 and `SharedTextSlotBytes` 311–334; `OrderedTree.PublishTexts` 964–978 | The walk over the shared keys of an entry is written several times | One member that yields the descriptors | — | done (S14R, part 1): `SharedTexts` yielded the descriptors; the references of a text stay for each node (F8). As merged it cost an insert and a delete of an index with a String part 4 to 8 %, found by the first start of the rented machine for S15, part 1, which carried the build before S14R: the `stackalloc` beside the loop of `NodeStorage.Retire` compiled it without tiering and kept it from being inlined into the retirement of a node, about 54 calls more on each insert and each delete, since a replace retires no node. Of two fixes measured on the second start, V1, the sum of the slot bytes back, came to 0.96 to 0.99 of the build before S14R on the insert-and-delete lines of `write-callers`, and V2, the shared keys of an entry walked by the ref struct `SharedKeys` with no `stackalloc`, to 1.01 to 1.08, with nothing lost on `index-long-text`; two lines whose rounds scatter for every build are not judged, readers of the other database beside one caller that inserts and deletes, and an insert and a delete with a common head of a long key. V2 is taken by the rule written before the start, in the brief of S15, part 1 (`docs/work/epic-1/sprints/s15.md`), and `SharedTexts` goes with it. V2 also makes a replace that changes a long text key and an insert and a delete with distinct heads 8 to 14 % faster on that machine, as measured on those lines only. Left from its review: `SharedKeys` repeats the `HasText` check its callers make, it has an unused `using`, and a few of its comments could read better, for the next refactoring sprint; the `using` is gone (S15R, 61b647e), the check is left, since it is on the write path, where E7 shows that a small change moves what the JIT makes; and no test holds the text bytes `NodeStorage.Retire` reports, a gap older than the fix, for the next sprint that touches the retirement of a node |

## Found while coordinating S14, part 2, 20 November 2026

The rest of this review is in the [archive](refactoring-archive.md#found-while-coordinating-s14-part-2-20-november-2026).

| # | Place | What is wrong | The simpler form | Status |
| --- | --- | --- | --- | --- |
| F10 | `src/Moltaro.Lattice.Samples/Limits/ReadLimitsSample.cs` and `MemoryLimitSample.cs` | Both samples show their limit held and never reached, so the block that catches the refusal never runs: a sample of a limit teaches half of it | The sample of the read limits shows a limit reached and the error an application sees, in S15, part 1, whose tests and sample extend those limits to a search; the sample of the memory limit shows a write refused for memory and what the application does next, in S24. Each still runs to the end: its catch block reports and the program goes on | done in part (S15, part 1): the read limits of a search, `ReadMemoryLimit` counting what the search remembers from the moment it is remembered and every entity of an answer by everything stored for it, `ReadTimeLimit` the engine time of its steps, the token looked at before a limit at every place; taken (S24), the memory limit |

## Architect's review after S15, part 1, 21 November 2026

The rest of this review is in the [archive](refactoring-archive.md#architects-review-after-s15-part-1-21-november-2026).

| # | Place | What is wrong | The simpler form | What must be shown unchanged | Status |
| --- | --- | --- | --- | --- | --- |
| H3 | `Engine/Entities/EntityTable.cs` (`Step`, `StandAt`) | What a round ended for is kept in three locals, one of them derivable, and written from two places at once: the branch that needs room sets `makesProgress` and the length of the entry and then calls `StandAt`, which updates the same two by reference; the length of the detached entry is computed twice; detaching the entry and writing the identity is written twice; the bound of a key repeats the rule of `ReturnedKeys.HasRoomFor` | `makesProgress` goes, decided after the protection from whether the search has a `WalkProgress` and the round asked for room; `StandAt` returns the length of the entry it could not stand at, 0 when it stood, with no flags by reference; one member of `SecondaryIndex` detaches at an identity and replaces the two pairs | The pinned bytes of a search and of a walk; the tests of `Engine/Indexes/Search` and of `Indexes/Walk`; the JIT listing of the callers of `Step` | done (S15R, 2357720), with `SecondaryIndex.DetachAt`. The shorter `Step` stopped inlining `ReadLimits.EndStep` and `ReturnedKeys.HasRoomFor`, which a listing of `Step` itself showed; both are marked for inlining, and the steps and their callers make the calls they made before. Left: the length of a detached entry is computed in the step and again in `StandAt`, and the bound of a text key repeats the rule of `ReturnedKeys.HasRoomFor`; the entry gave no form for either. The figures of the start of S16 are those of F13, whose step this is |

## Found while measuring S19, 24 November 2026

**Open, scalar `index-search` writer.** Beside eight typed readers taking the first
match of shared Int64 keys, the writer fell from 273,181 to 264,344 writes/s on
ARM64. The reader change was within its gauge. An x64 control restoring the old
ownership walk gave no consistent recovery within workstation variation. Inlining
of `WalkStructure` remains a hypothesis. [Measurements](epic-1/sprints/s19.md#s19-arm64-results)

Use the first independently justified rental. S20 checks publication locally and in
ARM64 ordering CI, and its encoded size is deterministic. The receiving candidate is
the S21 held-view Replace comparison on the same platform with room for this control,
then the first suitable S22 protected-view comparison. No rental is booked. The original
ARM64 archive has timings but no hot listing. The saved tiered x64 listing comes from
a serial driver and does not establish the call active in the ARM64 timing window.

In a separate diagnostic invocation, identify the code tier and the ownership call
active in the original concurrent scenario under its original timing and warm-up. Use
five rotated rounds of that writer and reader series, `e863f688`, an independent build
of it for the gauge, and `3066ea63`. Add a scratch `3066ea63` with `AggressiveInlining`
on `WalkStructure` only when the original base and head have that hot call difference
and the hint changes it in the scratch without another hot-path change. Recheck the
active code if the row is extracted for timing. A gain or fall requires a median
outside the gauge band and at least three paired rounds on that side. Attribute the
fall to the call only if the variant recovers to the gauge and the hot listings match
the timed code. Otherwise the five rounds check the effect and the hypothesis stays
open. There is no separate rental for this control.

## Architect's review of stages 2 and 3, 18 November 2026

The rest of this review is in the [archive](refactoring-archive.md#architects-review-of-stages-2-and-3-18-november-2026).

| # | What | The simpler form | Cost | What must be shown unchanged | Status |
| --- | --- | --- | --- | --- | --- |
| A10 | Comments (with C1 and C2): "brief of" 82 times, the planner 95, a date 65, a question id 67, a sprint number 237; the long class heads retell `docs/design/write-path.md` and `epoch-protection.md` | The convention of C1, applied to a file when an entry above touches it, never as one sweep; reasoning that exists nowhere else moves into `docs/design` in the same change | L in lines, none in behavior | — | done (6376dfd) for the files S13R touched and the files of S13; the other files as later sprints touch them, never one sweep |
