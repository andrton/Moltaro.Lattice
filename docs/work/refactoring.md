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

## Review of 18 December 2026

From the independent review of `0730040f`, part "architecture, code health and tests"
([decisions](epic-1/decisions.md#the-review-of-18-december-2026)). Paths are in
`src/Moltaro.Lattice.Engine/Engine`.

- **B7, taken (S33FR).** The journal's format and its encoders (`Journal`,
  `JournalBuffer`, `TransactionEncoder`, `RequestEncoding`, `StoreRecovery`) lie among
  the 44 files of `Writes`, and `Persistence` reaches into `Writes` for them. S36 and S37
  read the journal and the base without the coordinator. They move to a sub-folder of
  `Writes` with B1; moves only.
- **B8, open, for the architect's review at the end of stage 7.** The folders reach each
  other through the root namespace: `DatabaseParts` names Writes, Sets, Entities and
  Protection, and Writes, Maintenance and Persistence take the whole bag;
  `Sets/SetOperations` holds `EngineDatabase`. `FolderDirectionTests` drops every edge
  between a namespace and its ancestors, so it does not see these cycles, while
  `AGENTS.md` allows only the entry point to call into its sub-folders. The parts each
  folder uses are passed to it, and then the test is made exact; a change of a test's
  assertion is not a refactoring, so the test's change is a sprint's.
- **B9, joined to [S34](epic-1/sprints/s34.md).** With B5: the connection of a child —
  `MasterLink`, `PendingRequests`, the sender, the lock endpoint, `Follower` — is built in
  `EngineDatabase` once per instance. S34 builds it per connection in `Child`; its first
  commit moves the code and changes nothing else.

## After S33 and S34A

Architectural review of the whole engine at `fc96c847`, 18 December 2026. Paths are in
`src/Moltaro.Lattice.Engine/Engine`. Sound on inspection: the folders of Writes,
Persistence and Locks depend in one direction, and `LockBudget`, `ForwardedAttemptGroup`
and `LockReplies` stand where that direction puts them. One sender orders a child's
writes and lock requests. The registration cutoff holds. The two ways of waiting for
earlier uncertain writes differ on purpose (A08, A09 of [S34A](epic-1/sprints/s34a.md)).
`LoadTurn` and `LoadTurns` are the hardest part to follow and are sound.

The rest of this review is in the [archive](refactoring-archive.md#after-s33-and-s34a).

- **B1, taken (S33FR).** The write coordinator's logic is split rightly: one lock, one
  `Hold`, one state machine of `PendingWrite`, `MemoryRefusal` its only separate owner.
  Its files are not. `WriteCoordinator.Admission.cs` holds only the durable lookup,
  `.Receipts.cs` and `.Commit.cs` serve only the durable path, and the wait for reads of
  request pieces (`FreeRetired(token)`, `WaitForReadsOfPieces`, `StopWaitingForReads`)
  serves `RequestReceiver` and the batch builder. Regroup without a new type: the main
  file keeps the fields, the entry points and the pipeline; `Admission.cs` takes the
  barrier, identity, the first hold of MemoryOnly, replay and join and the refusal before
  admission; `Durable.cs` takes today's `Durable`, `Admission` and `Receipts`;
  `DurableCommit.cs` takes `Commit`; `MemoryRefusal.cs` takes both `FreeRetired`
  overloads and the piece wait, and its two pass-throughs go. Moves only: the method
  bodies stay identical. After S33F, whose part 5 removes the session from admission and
  whose part 4 changes the durable receipts. Classes per stage or an interface over the
  two modes are refused: they would share the same lock and state, and an interface puts
  a virtual call on the MemoryOnly path. With it, `MemoryOnlyPersistence` takes its
  sequence from the clock, as the durable commit does: its own counter `_next` always
  equals the clock's sequence plus one, since one group is in flight under the lock
  ([Q90](open-questions-answered.md#q90-should-the-held-memoryonly-completion-stay-a-test-seam)).
- **B2, joined to [S25Q](epic-1/sprints/s25q.md).** How an enumeration returns each
  entity once is written only in the 71-line head of `Entities/ReturnedKeys.cs`. S25Q
  extends that guarantee; it moves the text into the
  [ordered index](../design/ordered-index.md) and cuts the heads it touches.
- **B5, joined to [S34](epic-1/sprints/s34.md).** The lock endpoint of a child is
  attached after construction (`EngineDatabase`, the settable `PendingRequests.Locks`
  read as `Locks!` in `Follower`), and `ChildLockConnection.AcquireAsync` with
  `tryOnly: false` is used only by tests. S34 rewrites this construction: it builds the
  endpoint in `Follower` as a required argument, fresh for each connection, and drops the
  path only tests use.

## After S29

Independent architectural review of `706b2949`, 15 December 2026. Paths are in
`src/Moltaro.Lattice.Engine/Engine` unless another path is given. Sound on
inspection: `Persistence` depends on `Writes` and never the reverse, the provider
references only the contract, `BaseRuns` hands each run to one owner at a time, a
failed checkpoint gives back what it took, the provider sorts driver errors once
per connection, and the checkpoint and capture copies keep their own formats on
purpose. S33 and S34 code was barely touched.

The rest of this review is in the [archive](refactoring-archive.md#after-s29).

- **A7, joined to the [parallel placement follow-up](epic-1/sprints/s29.md#follow-up).**
  Master recovery uses `Child.Loading` (`ChildLoad.PresizeIndexes`, `ReceivedKey`,
  `TransactionKeys`). When a child's load moves into runs, the shared placer goes to
  `Engine/Loading`; moved alone now it would only move files.

## After S25W

Independent architectural review of `3df33918`, 13 December 2026.
The handshake, heartbeat placement, shared delivery signal, expiry on
malformed frames, pending lock, withdrawal, separate sender and answer
lifetimes, status, timer shutdown and controlled asynchronous disposal
were sound on inspection. The planner and coordinator joined both P3s
to upcoming work. No separate refactoring sprint.

The rest of this review is in the [archive](refactoring-archive.md#after-s25w).

- **Joined to [S34](epic-1/sprints/s34.md).** In `Follower.cs`, both
  calls to `ApplyNextAsync` (136, 179) pair `timeout` and `acknowledges`
  to express readiness. Pass one `bool ready` and derive
  `TimeSpan? timeout = ready ? null : _openTimeout` inside the method
  (249–364). Preserve acknowledgement boundaries, refusals before Ready
  and pauses after Ready. Run `OpenTimeoutTests`, `ChildOpenBudgetTests`,
  `HeartbeatHandshakeTests`, `ReceiveDeadlineTests`, `ChildReceiveBudgetTests`
  and `ChildApplyBudgetTests`. Compare forwarding p99 and reads with
  the parent and the gauge.

## After S25KR

Independent architectural review of `f412c712`, 13 December 2026.
The eight queued cases, key check after type resolution, batch charge
ownership, separate forwarding lifetimes, status and maintenance were
sound. The planner and coordinator joined the sole P3 to the disconnect
work in S34. No separate refactoring sprint.

- **Joined to [S34](epic-1/sprints/s34.md).** In `ChildWritePrecedenceTests.cs`,
  six cases before admission and three after the sender takes a write
  leave a real 30-second delivery timer running during 60-second waits.
  Expiry could produce the same `Unavailable` as a cut connection or
  `IndeterminateOutcome` as a child close. The review identified this
  risk by inspection. Freeze `DeliveryTime` with the existing `ControlledTime`
  in those nine cases. Keep the real wait bounds, barriers and assertions.
  Run all 19 test methods under ordering stress, including the eight
  queued cases.

## After S25T

Architect's review at `e6807ee4`, 13 December 2026. No separate
refactoring sprint. The forwarding queue, reply decisions, cancellation
registration and separate wait for local application still serve distinct
purposes.

The rest of this review is in the [archive](refactoring-archive.md#after-s25t).

- **Joined to [S34](epic-1/sprints/s34.md).** When changing child connection
  setup, construct `ChildSender` in `Follower` alongside its receiver.
  `EngineDatabase` currently passes both the sender and its `PendingRequests`.
  Building it with the follower's own queue removes the extra argument and
  prevents mismatched queues. Keep attachment after catch-up and before
  Ready, one deadline timer per connection and cleanup after both loops.
  Check queuing, reply evidence, send completion and memory at open.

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

## Architect's review after S20 and S20I, 25 November 2026

The independent review read `main` at `6f10cbd8`. It covered the packed collections,
their write and lookup callers, and the position-clock correction. The planner and
coordinator assigned its findings as follows.

The rest of this review is in the [archive](refactoring-archive.md#architects-review-after-s20-and-s20i-25-november-2026).

| Place | Finding and disposition |
| --- | --- |
| `PositionClock` (`_targets`, `_byTarget`, `Publish`, `Wake`) | Assess one pending-target index in S34, with Deadline and ChildDeadline checks, the clock-waiter allocation and contention scenarios, and the hot Publish listing and ARM64 measurements. Keep first reach recorded in publication and wait completions outside both locks. |
