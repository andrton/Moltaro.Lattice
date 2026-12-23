# S33FR · The write coordinator regrouped, the journal in a folder, one timer rounding

**Refactoring · After [S33F](s33f.md#record), [S33G](s33g.md#record) and [S33H](s33h.md#record) ·
branch `refactor/s33fr`**

Carry out B1, B7 and B10 of the [refactoring backlog](../../refactoring.md), with the removal of
MemoryOnly's own counter that B1 and [Q90](../../open-questions-answered.md#q90-should-the-held-memoryonly-completion-stay-a-test-seam)
name, and the shared test wait handed over by [S33H](s33h.md#record). Nothing else: no new
behavior, no fix of a defect, no assertion of a test changed and no test removed. A
refactoring sprint has no breaker ([process](../../process.md#review)).

- **Order.** One commit each, so that every commit builds and passes: B7, B1, the counter,
  B10, the test wait. Comments never ride in a commit that moves code.
- **B7.** `Journal`, `JournalBuffer` and `JournalEffect` move to `Writes/Journaling`, namespace
  `Moltaro.Lattice.Engine.Writes.Journaling` (a namespace `Journal` would hide the class
  `Journal` inside `Writes`); their users gain a `using`. Moves only. If a
  moved type needs a type of `Writes`, that edge is reported in the record; if the
  folder test refuses the new folder, stop and report it.
- **B1.** The partial files of `WriteCoordinator` regrouped as B1 says, without a new type:
  the main file keeps the fields, the constructor, the entry points and the pipeline;
  `Admission.cs` takes the barrier, the identity, the first hold of MemoryOnly, replay and
  join and the refusal before admission; `Durable.cs` takes today's `Durable.cs`,
  `Admission.cs` and `Receipts.cs`; `DurableCommit.cs` takes today's `Commit.cs`;
  `MemoryRefusal.cs` takes both `FreeRetired` overloads and the wait for reads of request
  pieces, and the two members of `MemoryRefusal` that only pass a call on go. Every moved
  method body is identical to the byte; only the callers of a removed pass-through change.
- **MemoryOnly's own counter.** `MemoryOnlyPersistence._next` always equals the clock's
  sequence plus one, since one group is in flight under the lock. It goes: the sequence
  comes from the clock, as the durable commit takes it; `IPersistence` is unchanged. The
  test doubles `HeldPersistence` and `YieldingPersistence` keep their counters: they have
  no clock, and tests assert the sequence they return.
- **B10, left to S34.** Not a refactoring: see the record. As briefed, `PositionClock.TimerDelay` was to be the one form: zero for a remaining time at or below
  zero, otherwise rounded up to the whole millisecond. Every timer armed or re-armed with a
  remaining time goes through it — `PeerDeadline`, `PendingRequests`, `DeliveryTail`, the
  loop of `Checkpoint` and the present callers — and drops its own clamp at zero; the
  floor of 1 ms in `PendingRequests.ArmReceive` and `LockWaiter.ShortestDelay` go. A timer
  then fires at most one millisecond later than today and never before its deadline, so it
  is armed once instead of again and again in the last millisecond. Where a remaining time
  at or below zero armed 1 ms and now arms zero, the record names the callback and shows
  that it ends the wait then and does not re-arm. A timer is never armed with a negative
  delay. If a test fails, or its meaning changes because a timer fires later, stop and
  report it: that is a finding, not a test to edit.
- **The test wait.** One wait "until a condition holds, within the bound of a test wait",
  with an asynchronous condition, beside `Eventually.HoldsAsync` in
  `Moltaro.Lattice.TestSupport/Concurrency`, replaces the private polling loops of the
  PostgreSQL tests that wait for a condition: `LeadershipTests`, `LostCommitTests`,
  `LateBaseSaveProbes`, `LateCommitProbes`, `RefusedOpenProbes`, `RefusedOpenTests`,
  `KilledMasterTests`. The condition of each stays; each wait has the bound of a test wait
  and fails with a message when it ends, as `Eventually.HoldsAsync` does. A loop that
  retries an action and returns its result is not such a wait and stays.
- **Checks.** Before (`913a826f`) and after: the whole Release suite with the PostgreSQL
  lane, the format check after a Debug build, the samples to the end.
- **Measured.** B7, B1 and the test wait change no compiled path but the removed
  pass-throughs. The counter is on the commit of every MemoryOnly write: the JIT listing of
  `WriteCoordinator.Commit` and of `MemoryRefusal`'s callers of the removed pass-throughs,
  before and after, shows no other change; if it does, the write lines go on the next
  start of the ARM64 machine. B10 is off the read and write paths.
- **Investigation, not a change.** Eight suites of the engine's tests, run under load beside
  the PostgreSQL probes of S33H, stayed at one core each for more than ten minutes. The
  load is reproduced on the workstation, and a suite in that state is dumped to tell a
  hang from a long phase. A hang is a defect: it goes to the planner with its stacks, and
  its fix, a change of behavior, is not part of this sprint.
- **Review.** One reviewer answers one question: is the code simpler to read, and is
  everything it guaranteed still guaranteed. It checks that every moved method body is
  identical and that no assertion changed.

## Record

One coordinator. Implementer Opus 5.5 high; reviewer Opus 5.5 xhigh; the investigator of the
load Opus 5.5 high. One round of review and the coordinator's check of its fixes.

- **Change.** B7 `cb83faff`, narrowed by `09e8aff5`: `Writes/Journaling` holds the journal
  alone. `TransactionEncoder` encodes what children receive, `RequestEncoding` a forwarded
  request and its fingerprint, `StoreRecovery` the backoff of `DurableStore`; none is the
  journal, and they stay in `Writes` (the reviewer's P3). The journal uses `PreparedWrite`
  and `SparseChange` of `Writes`; what S36 and S37 read of it (`Journal.TryReadEffect`,
  `JournalEffect`, `Journal.Digest`) uses no type of `Writes`. B1 `002329af`, with the
  fields of the durable path moved to the main file in `09e8aff5`: the main file goes from
  1,996 to 1,499 lines. The counter `332b3cb6`: `MemoryOnlyPersistence` gives the clock's
  sequence plus one; `HeldPersistence` and `YieldingPersistence` keep theirs, since tests
  assert the sequence they return. The test wait `94a6feca`, fixed in `bfac2c8c`: an
  overload of `Eventually.HoldsAsync` with an asynchronous condition, polled every 10 ms as
  the loops it replaced were, replaces them in six PostgreSQL test classes; the loops that
  retry an open and return its result stay. Each wait now has its own bound and fails with
  a message; in `LateBaseSaveProbes` the three waits had shared the bound of the test.
- **B10, not a refactoring.** With every re-armed timer rounded up to the whole millisecond,
  six engine tests failed, because they state exact deadlines under controlled time; no
  test was edited. The planner moved B10 to [S34](s34.md) as a behavior item
  ([backlog](../../refactoring-archive.md#after-the-last-review-round-of-s33f)). The patch and its
  test output are kept outside the repository, in the folder `s33fr-b10` of the
  measurements.
- **Measured.** JIT listings, Release: `WriteCoordinator.Commit` is the same after B1 and
  after the counter; `MemoryOnlyPersistence.CommitAsync` goes from 78 to 37 bytes, an
  interface call fewer; the two callers of the removed pass-throughs lose one indirection.
  No line goes to the machine.
- **Review.** No P1, no P2. A comparison of all 192 members of the write coordinator before
  and after: 186 identical in body and comments, the rest the two removed pass-throughs
  written at their callers and the two fields that replace them. The counter shown equal to
  the old one on every reachable path. P3: the folder above; a stale name in
  [operation-retry-protocol.md](../../../design/operation-retry-protocol.md). P4 taken:
  unused usings, the poll interval and the comment of the wait. **Hardest to follow**
  (reviewer): admission now runs through three files, with the scope of the close barrier
  passed along them.
- **After S33FL.** `main` at `f8a0ba50` merged in `5f7ccdb8`: S33FL's comment on the advertised
  generation went into `WriteCoordinator.Durable.cs`, and its new probe of `LateBaseSaveProbes`
  waits with the shared `Eventually.HoldsAsync`. On ARM64, beside load, 1 of 16 engine suites
  failed `TurnRaceProbes.A_waiter_whose_clock_moves_past_its_OpenTimeout_while_it_decides_its_wait_is_still_ended`,
  a race of the probe older than this sprint: it marked the moved clock before the waiter armed
  its timer, so its four steps could all run before that timer existed. A hold of one second at
  that point made all four cases fail every time; the probe now goes on once the waiter's own
  timer is armed (`2ecfb403`), with no assertion changed. The time left of a waiter is always
  positive, so no engine change.
- **Handed on.** The eight suites that stayed at one core under load in S33H were in a long
  phase, not a hang: the last ten minutes of every suite are the three collections that run
  one test at a time, and two dumps of each of two suites, minutes apart, showed the
  `StillAsync` loop of `HeadroomTests` settling the heap, with no lock held. Run beside the
  PostgreSQL probes, the load made tests of `main` fail; they go to
  [S33FL](s33fl.md#record): `UpdateBitmapTests` 7 of 16 suites,
  `RetirementCrashProbes` 4 of 16, `ChildDeleteReserveProbes` (65,532 where 8 to 15 was
  expected) 1, `TwoChildrenLoadingTests` and `UnlistedDeleteReadTests` 1 each, the
  PostgreSQL probes 34 of 2,328 runs (`LateCommitProbes` 18 times), and
  `VersionReadAllocationTests` (48 bytes more), which failed in two full runs, at `main`
  and at `94a6feca`, while builds of other worktrees ran. Outputs and dumps are kept outside
  the repository, in the folder `s33fr-load` of the measurements.
