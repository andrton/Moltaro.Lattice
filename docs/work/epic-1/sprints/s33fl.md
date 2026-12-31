# S33FL · Fixes of tests failing under load on main, before S33FR

**Track:** full · **Needs:** S33H · **Before:** S33FR

**Why here.** A load investigation of `main` at `913a826f` (eight engine suites at once beside
waves of the PostgreSQL probes, on a workstation with other work) found tests that fail. One of
them also failed in the full verification of S33FR, which therefore cannot merge. The
[failure rule](../../process.md#cost-against-value) holds: each failure is fixed, never parked
or run again until it passes. Load is not a cause: each one has a concrete cause, named in the
record. The raw outputs and dumps are kept outside the repository.

- **Goal.** Every test below passes under the load that broke it, for a named cause.
- **Contract.** None. A fix in the engine changes no public member.
- **To read.** The [failure rule](../../process.md#cost-against-value), the
  [test rules](../../../../AGENTS.md#tests-and-samples) (wait for a position, never sleep where
  a deterministic way exists), and the decision record or brief that states the guarantee the
  failing test holds, named by each part below.

## The failures

Counts are from sixteen loaded engine suites at `913a826f` on the workstation (two rounds of
eight), and about 2,300 runs of the PostgreSQL probes beside them. The same load on the ARM64
machine showed none of 1 to 5 in sixteen suites, failures 7 and 8 once each, and the case of
`LateCommitProbes` at line 75 in 95 of 2,104 probe runs.

| # | Test | Failure | Count |
| --- | --- | --- | --- |
| 1 | `VersionReadAllocationTests.Read_by_key_by_name_allocates_the_returned_record_what_it_holds_and_the_filled_version`, both cases | 48 bytes above the expected figure, on line 79 (the `String` version) | A busy machine, one suite alone; the full verification of S33FR. Passes alone on a quiet machine |
| 2 | `RetirementCrashProbes.A_crash_between_two_removals_leaves_only_expired_receipts_...` | Expected 2, actual 1 | 4 of 16 |
| 3 | `UpdateBitmapTests.A_large_bitmap_uses_multiple_reply_frames_and_keeps_every_bit_in_request_order` | `LatticeException`: the master may have received the write | 7 of 16 |
| 4 | `ChildDeleteReserveProbes.A_composite_delete_of_exactly_one_frame_commits_on_a_full_child_...` | `HeldInventory.LeaveAbout`: 65,532 bytes left where 8 to 15 were expected | 1 of 16 |
| 5 | `TwoChildrenLoadingTests.Two_children_that_load_at_the_same_time_under_writes_...` | The connection was closed by the master during the load | 1 of 16 |
| 5 | `UnlistedDeleteReadTests.Entries_of_one_read_that_each_come_within_the_attempt_timeout_...` | `OperationCanceledException` from the controlled provider's journal read | 1 of 16 |
| 7 | `LoadReservationOwnershipProbes.Close_or_abort_at_each_point_of_a_load_leaves_no_array_of_the_connection_reachable`, (load, abort) and (reservation, abort) | The master cannot listen: the address is already in use | ARM64, 1 of 16 suites each |
| 8 | `TextMetadataMigrationTests.Texts_stay_unique_and_allocate_nothing_per_hit_while_colliding_entries_migrate`, Utf8 and Utf16 | `HeldInventory.ExpectAtRest`: 7,245 bytes more held at rest than expected | ARM64, 1 of 16 suites each |
| 6 | PostgreSQL probes (`LateCommitProbes`, `LateBaseSaveProbes`, `JournalPartitionProbes`) | Npgsql and `CREATE DATABASE` timeouts in class fixtures; `LateCommitProbes ...runs_exactly_once(terminated: True)` at line 75, where ending the leadership found no session holding the lock | 34 of 2,328 runs; the latter 18 times |

A P4, only if the fix is plain: the two `HeadroomTests` take four to five minutes each under
this load, in a loop that collects twice and waits a millisecond until two readings agree. It is
not a defect.

## How each failure is closed

- **A case that reproduces the failure comes first**, committed before the fix. Where a
  deterministic input can hold the race open (a held reply, a gate in a controlled provider), the
  case uses it; otherwise the failing test repeated under load is the case, and its count is
  recorded.
- **Where the cause is in the engine**, the fix is a change of behavior: its tests are committed
  first and checked against this brief before the fix; a breaker probes the guarantee the fix
  states.
- **Where the premise of a test is wrong**, the fix is in the test and changes no assertion,
  unless the record states why the assertion itself was wrong and what it now counts.
- **Proof.** The failing test is repeated under the load that broke it, on the workstation,
  before and after its fix, and the record gives both counts. The suites named by the counts also
  run on the ARM64 machine.

## Acceptance

- For each failure the record names the cause, the reproducing case and its commit, the fix, and
  the counts before and after.
- A loaded round of the same form at the final commit has none of these failures, and the full
  suite passes on all four checks of the pull request.
- No assertion of a test is loosened without a stated reason in the record; no test is skipped.
- **Out of scope.** Any change of the public contract, and anything that is not the cause of one
  of these failures. What the investigation finds besides goes to the
  [open questions](../../open-questions.md).

## Record

One coordinator. Implementers of five parts, reviewer and breaker Opus 5.5; reviewer, breaker and
the implementer of an engine fix at xhigh, the others at high. Raw outputs are kept outside the
repository. From the owner's word of 20 December the workstation ran no load: it built, checked the
format and ran focused classes, and every count under load below is from the ARM64 machine unless
it says otherwise.

| # | Cause | Reproduced | Fix | Before → after |
| --- | --- | --- | --- | --- |
| 1 | Code not yet optimized, or instrumented by tiered compilation, boxes both halves of `$"{_high:x16}{_low:x16}"` in `LatticeRevision.ToString`: 2 × 24 B | `f07c30f3`–`a830a8ec`, a case in its own process with optimization put off | `ea41067c`, `string.Create` and `TryFormat`, in the product | 6 of 6 → 0 of 6 |
| 2 | The leadership watcher ran between the two removals and faulted the master | The probe repeated under load | `385bdb6b`, `e3659685`, `ac154b57`: a check of the leadership between the removals, each store lost where it is lost | Workstation load 4 of 440 → 0 of 440 |
| 3 | A MemoryOnly master's sender waited for the lock of the writes to advance a due generation, and the check of claims before a send took that lock; a large write held it past the child's silence | `051738b2`, `d6d7177f` | `4cf1ff48`, `315248df` in the engine: a sender never waits for that lock and retries a due generation within a second | Workstation 7 of 16 suites at `main`; ARM64 2 → 0 in the focused pair, 0 in 16 loaded suites |
| 4, 8 | A forwarded request's charge is released when its send ends, which can come after its reply: a reading at rest came too early | The probes repeated under load; `c0e46070` states the order | `98dc62e5`, `559c697b`, `2262f66b`, `1ee8a68c`: wait for the master's receipt of the next `Applied` | Workstation load 1 of 4,080 and 5 of 1,020 → 0 |
| 5 | A held load outlived the master's `SlowPeerTimeout` of 30 s | `273588c5` | `c4be1b70`: that master waits beyond the bound | 1 of 4 → 0 of 10 |
| 5 | The read of unlisted deletes timed its attempt on the system clock | `dafb77dc`, `0dbd4f2b` | `89e0decd`–`bedb58c3`, in the engine: every attempt of a checkpoint has its deadline on the checkpoint's clock | Workstation load 4 of 520 → 0 of 520 |
| 7 | A port saved after a close was taken by another test's connection before the second listen | `d861c699` | `77b40c83`, `4d6ebbd7`, `16b6e42f`: listen at a separate 127/8 address | ARM64 1 of 16 suites → 0 of 16 |
| 6 | `LateCommitProbes:75` polled `pg_locks` over the whole cluster and saw another test's lock; the timeouts were a disk stall of `CREATE DATABASE` on the workstation's container | Server log 5 of 158 early polls | `0dbbafd2`, `f250eb29`: polls scoped to their own database and backend; `ac6633c8`: a connection waits the bound of a test | ARM64 probes 95 of 2,104 → 0 of 2,200 |

**The workstation's disk.** `CREATE DATABASE` there took 8 to 14 s, writing its relation map under a
lock with a sync to the disk of the container, against a test attempt of one second. The master
then faults, which is correct. The probes on the workstation ran on a server with `fsync=off`;
nothing in Git changed for it, and the ARM64 machine and CI keep the default.

**Failures on the way, all in test code, no assertion changed.**

- `DeliverySendTests`: a reset before the child had read the master's reply. That is a master not
  reached, so the child loaded again. `85bb3ea4`, stated by `6bbb426b`.
- `WithdrawnRequestTests`: the link saw the child's `Applied` before its sender disarmed the timer
  of that send. Reproduced by a send that reports completion late; fixed in `5bfa553f`. ARM64:
  1 of 8 suites → 0 of 200 runs.
- `LineOfMemoryTests`: the tail revoked a child whose `Applied` came late: 7,340,858 B against a
  ceiling of 6,710,886. Reproduced with a held receipt, 5 of 5; fixed in `f2a6657a`.
- `ForwardedBatchHeadTests`, already on `main`: the master let go of the child that supplied the
  Hello after the reading at rest. That frees 344,312 B, the buffers of one connected child.
  `971edfe1`. ARM64 at `main`: 4 of 400 namespace runs.
- `PieceWaitTests`: the test counted the bytes the child had sent, while the master counts what has
  arrived. Reproduced with held bytes, 3 of 3; fixed in `400bf00f`.
- `DatabaseNameProbes`, already on `main`: a flood's children carried the name every test's master
  has. One of them opened on another test's master at the port its master had freed. Reproduced in
  `77c69485`; fixed in `5bdf4e15` with a name no master has. ARM64: 1 of 300.
- `LateBaseSaveProbes`: the same flood reached the probe's proxy, at a port that proxy had been
  given, and the proxy's stall held a child of the flood in place of the save. Reproduced in
  `fd9c6373`. Fixed in `85c8ded9`: the proxy stalls only a connection the server has answered.
  ARM64: 1 of 2,280 probe runs.
- Tests of this sprint, each reproduced with a held step:
  - `HeldGenerationTests` and `DueGenerationRetryProbes` did not wait for the master to acknowledge
    the child's first `Applied`. That acknowledgement took the lock at the test's one wake.
    `9c8566de`. ARM64: 11 and 9 of 300.
  - `HeldWriteHeartbeatProbes` opened before the late child had sent its piece, so the send
    straddled the step that moves the clock. `19c6eab3`. ARM64: 1 of 300.
  - In another case of `HeldWriteHeartbeatProbes`, the delivery of the tail's timer ran after the
    holder let go. A pending acknowledgement then revoked the expired claim first, as it should,
    and the timer was no longer due. `0ef57ea8`. ARM64: 2 of 300.

**Review.**

- Round 1: one P2 (no committed case stated the order behind 4 and 8) and two P4s.
- Round 2: one P1, the unoptimized case, whose launcher waited inside a region without collection.
  - Three P2s: the breaker's probes on system-clock margins, and a wrong `OperationExpired` that
    `4cf1ff48` opened.
  - Three P3s.
- Round 3: one P2, a race between the two reads of the generation (`315248df`), and three P3s.
- Every finding is fixed.
- The hardest part, per the reviewer: whether one second of retry closes the generation for every
  thread that can advance it.

**Breaker.** It probed the checkpoint deadlines, the held lock (heartbeats, claims and revocation)
and the generation retry. Every probe passes, and each one on the lock fails against the engine
before its fix. It found one more case of a write refused as expired, a wake just before the due
time; that case was already on `main` and goes to S34 with
[Q94](../../open-questions-answered.md).

**Open questions.** [Q95 to Q98](../../open-questions.md):
- a connection in its handshake at a reading at rest;
- a status request that waits for a write;
- two failures of `BatchMemberChargeTests` that were not reproduced, explained since as a fault of the
  test ([Q97](../../open-questions-answered.md));
- a close that waits for a checkpoint's attempt.

`TextMetadataMigrationTests` failed its check of no allocation only in a harness that ran it
outside its collection, so that failure is not one of the suite.

**Final.** ARM64, at `66b3b2a6` and at the final commit `0ef57ea8`, which differ only in test code:
- 24 of 24 loaded engine suites passed; the PostgreSQL probes failed 0 of 3,384 runs.
- At `main` the same form failed in 95 of 2,104 probe runs.
- The quiet suites passed: engine 4,781, PostgreSQL 171.
- `DatabaseNameProbes` and `HeldWriteHeartbeatProbes` passed 300 of 300 each beside load.

The workstation, with no load: one ordinary full run at `8c9b0bce`, 7,471 tests, none failed.
