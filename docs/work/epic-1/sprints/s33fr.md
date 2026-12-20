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
- **B7.** `Journal`, `JournalBuffer`, `JournalEffect`, `TransactionEncoder`,
  `RequestEncoding` and `StoreRecovery` move to `Writes/Journaling`, namespace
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
