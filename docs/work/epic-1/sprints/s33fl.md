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

Not started.
