# S24BR · Refactoring after S24B

**Track:** refactoring · **Needs:** S24B

The entries taken from the [architect's review of 27 November 2026](../../refactoring-archive.md#reviews-after-s24r-27-november-2026)
that S24B does not remove, joined by what the architect's review after S24B takes. The
coordinator of this sprint starts that review first and gives the architect the list
below, so it says which entries S24B has already removed and what it adds.

- **Goal.** The write path of the master and of the child is read in one place for each
  rule, and the test hooks of the engine have one form; nothing the code guarantees and
  no measured figure changes.
- **Contract.** None.
- **To read.** The [reviews of 27 November 2026](../../refactoring-archive.md#reviews-after-s24r-27-november-2026);
  [the architect's review](../../process.md#the-architects-review); the [S24B](s24b.md) record.
- **Entries.** One preparation bracket for the master and the child
  (`WriteCoordinator`, `WriteExecutor`, `ReceivedChanges`); one refusal ladder; one
  preparer of an update member in `WriteExecutor`; a refusal by memory reported one way
  on one path, a result where the outcome is expected; one hook mechanism for the test
  inputs of the engine and inspection members in `TestAccess` partials instead of
  measurement-only members in storage types; the remaining test reads of private fields
  by name replaced with named internal inspection members, each assertion keeping its
  meaning; the two folder cycles broken (Engine.Writes ↔ Engine.Delivery,
  Access.Binding ↔ Access.Updates) and a test of the direction between folders; the
  heads of `WriteCoordinator`, `ReceivedChanges`, `WriteExecutor` and `RetiredMemory`
  cut to what the type is for, its guarantees and what protects its state, with the
  narrative moved to the design reference, in a commit of its own.
- **Acceptance.** The rules of a refactoring sprint in the
  [development process](../../process.md#the-architects-review): no assertion changes,
  no test is removed, the suite and the format check pass before and after, and each
  measured path it touches is measured again against its exact parent and does not fall.
- **Carried from S24B.** Its closing measurement on the rented ARM64 machine includes the
  read-by-key series against pre-S24 `dd519ba4`. The follow-up of the S24B record
  ("Closing measurement") closes when the rows of reads of a class alone have bands below
  1.10 and lie inside them.
- **Out of scope.** Any change of behavior or of a charge; the lifecycle (S25L).

## Record

The refactoring is `db4f841d` to `032d56f0` on `7127e778`: the architect's review, then one
commit for each taken entry, with the code before its comments. What each entry became,
and what changed while it was done, is in the
[backlog](../../refactoring-archive.md#s24br-verification). The shipped contract and engine changed
by 955 lines added and 1,571 removed across 74 files. Most of that is narrative that moved
from the heads of types into the design reference. One session at xhigh coordinated. Its
agents were:

- the architect, at xhigh;
- an implementer, and a second one for the heads of types, both at high;
- the author of the measurement kit, at high, and its reviewer, at xhigh;
- the narrow reviewer, at high;
- the investigator of three intermittent tests, at xhigh.

**Tests.** A test file changed only how it reaches a value. The refactoring, `db4f841d` to
`032d56f0`, changed 336 files of the test projects and TestSupport, and 55 of the
measurement program. The changes:

- the folder `Budgeting`;
- named inspection members instead of fields read by name, so that `RootSlotBudgetTests`
  reads `RootTable.MostPages` instead of reflecting on it;
- the read slots of the host through `ReadEpochs.HostSlotCount()`;
- comments that state a rule instead of citing its history.

No assertion, expected value or test name changed, and no test was removed. Two tests were
added, of the direction between folders in the contract and in the engine. The reviewer
held every changed test file against its parent, assertion by assertion. The Release suite
gave these counts:

| Revision | Tests | Passed | Skipped |
| --- | ---: | ---: | ---: |
| `7127e778` | 4,982 | 4,853 | 129 |
| `bc235822` | 4,984 | 4,855 | 129 |
| `dc567e21` | 4,984 | 4,855 | 129 |

The format check passed on all three revisions, and the samples passed on the first two.
`dc567e21` is the fix of an intermittent test, described below.

**Review.** One narrow reviewer, on a worktree of its own.

| Round | Head | P1 | P2 | P3 | Closed by |
| --- | --- | ---: | ---: | ---: | --- |
| 1 | `663f6c7c` | 0 | 1 | 5 | `50ea3696` to `bc235822` |
| 2 | `bc235822` | 0 | 1 | 1 | `1ad8b519`, `032d56f0` |
| 3 | `032d56f0` | 0 | 0 | 0 | — |
| Test fix | `dc567e21` | 0 | 0 | 0 | — |
| Record 1 | `3493370d` | 0 | 0 | 7 | `94d0a399` |
| Record 2 | `94d0a399` | 0 | 0 | 0 | One P4, closed in the commit after it |

- **Round 1.** Its P2 was the shared persistence double: it walked about 100,000 recorded
  commits inside a timed region of the batch-writes scenario. The two doubles were kept
  apart again.
- **Round 2.** Its P2 was a sentence of the budget's accounting rule that stated more than
  the code does.
- **Round 3.** It compared the code tokens with the comments stripped and found that its
  two commits change none.
- **The kit.** It was reviewed in three rounds before any result was read.
- **Hardest to follow**, by the reviewer's word: the frame loop of `Follower`, where a
  frame refused before Ready ends the open and one refused after it waits for memory.

## Closing measurement

The revisions were pre-S24 `dd519ba4` (B), the parent `7127e778` (P), the candidate
`bc235822` (C) and a twin of the candidate (T). Each was built in Release from its own
archive. The commits after the candidate change only comments, documents and one test.
The raw evidence is kept outside the repository:

- the Windows evidence: `a59f8034…`;
- the ARM64 package: `1c764c02…`;
- the ARM64 results: `228a02ab…`.

**Windows** (x64, 20 logical processors, .NET 10.0.15). The figure is the allocation per
pair, in windows of the lower state, over six rotated rounds. Criterion: the median of
C − P is at most 1.0 B. Verdict: PASS.

| Lane | P | C | T | Median C − P |
| --- | ---: | ---: | ---: | ---: |
| Public pair, two texts | 120.02 | 120.02 | 120.02 | −0.006 |
| Public pair, six texts | 120.04 | 120.04 | 120.05 | +0.002 |
| S14 control, two texts | 600.00 | 600.00 | 600.00 | 0.000 |
| S14 control, six texts | 600.00 | 600.00 | 600.00 | 0.000 |

**Cold batch.** P and C are equal row for row on Windows and on ARM64. For 1,024, 2,048
and 4,096 texts the chain visits are 3,802, 7,554 and 14,980, and the migration steps are
1,276, 2,554 and 5,108.

**FullOpts listings.** They cover 281 methods, 250 of them named or changed by the diff.

- **Differences.** 32 methods differ on x64 and 36 on ARM64, and each difference is
  explained. Six differ only on ARM64, by field offsets, register allocation and constant
  handles reached as base plus offset; their calls and inlining decisions are the same.
- **Inlining.** One inlining is lost: `MasterLink.ConnectAsync`, in a child's load, once
  per open.
- **Calls.** Ten methods gain a call. One is the lost inlining above, and the other nine
  are on a refusal path or at close.
- **Removed before the measurement.** Two earlier forms added a call on a measured path,
  and both were gone before the measurement:
  - a wrapper around `TransferBuffer.PrepareAppend`, one call more on every frame of a
    transaction that spans frames, removed by `853f79cc`;
  - the tagging of replaced directories out of line, removed by `92ca76f3`.

**Rented ARM64 machine** (Linux, 16 cores, .NET 10.0.15). Six rotated rounds. The series
ran from 06:08:26 to 06:38:38 UTC, and its end was seen only at 07:31. The end of a series
is told by its result marker on the machine, not by an ssh session that is still open.

- **Band.** The band of a row is max(1.03, the largest C/T or T/C of the six rounds).
- **Slower.** A row is slower when its paired median is above the band and at least five
  of six rounds are above 1.
- **Bytes.** Bytes fall when the median of C − P is above τ = max(0.5 B, the largest
  |T − C|) and at least five of six rounds are above 0.

Verdict: PASS. No judged row is slower, and no bytes row falls.

| Row | C/P | Band | Judged bytes, median C − P |
| --- | ---: | ---: | ---: |
| Reads by key, steady form, four series, p50 and total | 1.000–1.041 | 1.046–1.092 | 0.00 |
| Reads by key, steady form, four series, p95 and p99 | 1.000–1.111 | 1.032–1.229 | |
| S16 indexed write, key changes and kept | 1.013–1.016 | 1.030–1.056 | 0.00 |
| S23 text write, four profiles | 1.001–1.007 | 1.030–1.039 | 0.00 |
| S20 partial updates, four forms | 1.000–1.007 | 1.030–1.137 | −1.03 to 0.00 |
| Child application: one, batch, follow-8 | 0.9996–1.005 | 1.030–1.066 | −0.02 to −0.01 |
| Forwarded writes: one, 16, a batch, at p50 | 0.979–1.055 | 1.067–1.238 | −0.10 to +12.55 |
| Batches of 32, 1,000 and 10,000 | 0.997–1.050 | 1.051–1.190 | −0.08 to +0.01 |

- **Wide bands.** Where a band is wide, a row supports only "not resolved slower". These are
  forwarded writes of 16, at 1.22 and 1.24, batches of 32, at 1.16 and 1.19, and the p99
  rows of reads.
- **Bytes per read alone.** They are equal on B, P, C and T: 280.03 B for a class and
  368.03 B by name. The rows of the bytes column are the judged rows of bytes only; the
  series of reads beside a writer and follow-8 are reported.
- **One reported row is slower.** It is p50 of reads by name alone in read-s24b, the form
  close to the one S24B ran, which is not judged. C/P is 1.054 against a band of 1.053. The
  difference is one step of the 40 ns counter, and why P read one step lower is not found.
  - P read 720–800 ns, and C, T and pre-S24 read 760–840 ns.
  - C/B is 1.000.
  - The diff changes no method of the read path; the types it reads through only gain
    inspection members.
  - In that form methods compile inside the timed calls, up to 20 of the read path in a
    call by name alone. In the steady form the same row is C/P 1.000.

**The follow-up of S24B is not closed.** It asks for reads of a class alone against
pre-S24, in the steady form, where no read-path method compiled inside a timed call in any
of the 24 processes.

| Row | Band | C/B | Closed |
| --- | ---: | ---: | --- |
| p95 | 1.069 | 1.000 | Yes |
| Total | 1.092 | 1.013 | Yes |
| p99 | 1.229 | 1.041 | No: the band is not below 1.10 |

The p99 band comes from round 5, where C read 1,720 ns and its twin, the same build,
read 1,400 ns. The p99 of a million reads near 1.5 µs varies by up to 23 % between
processes of one build. The steady form removed the warm-up that widened the bands of
S24B: in read-s24b, close to the form S24B ran, the bands are 2.42 at p95 and 2.15 at p99,
with 445 read-path compiles inside the timed calls.

The planner's disposition:

- The p99 row stays open.
- Compilation inside the timed calls is ruled out as its cause, since no read-path method
  compiled in one.
- It is not resolved slower. Its band is too wide to say more, and the cause of the width
  is not found.
- It moves to the closing measurement of S25, which finds the cause or brings the planner
  the alternatives it tried.
- S24BR runs no further series.

## Intermittent tests

Three tests failed once each in the sprint's runs on a loaded workstation. Each was run
again under the same repetition and load on `7127e778` and on `bc235822`. All three are
older than this sprint.

- **`ResidentDescriptorViewTests`**, a held view following a published edge, has its
  cause in the test.
  - **The cause.** The background maintenance moved the block that the test had placed by
    hand into a slot that the test's fillers freed. A view opened after that borrowed the
    moved copy.
  - **The evidence.** Under combined load it failed 54 times in 5,844 runs on the two
    revisions. Each failure had exactly that one move. With the maintenance off it failed
    0 times in 8,795 runs.
  - **The fix.** `dc567e21` opens the master of the test with `DisableBackgroundMaintenance`,
    as the tests that place storage by hand do. No assertion changes, and it was reviewed
    as an item of its own.
- **`HeadroomOnManyProcessorsTests`**, with 128 processors, failed before its child reached
  the test's code or the engine.
  - **What happened.** The test ended after 36 ms. Its child exited with 0xC0000142
    (STATUS_DLL_INIT_FAILED) and no output, before any managed code ran.
  - **The named cause.** The start of a Windows process on a loaded workstation; it is
    named, not proven.
  - **Not reproduced.** About 100 runs a revision under load, and 17,795 process starts,
    did not fail.
- **`SdkTypedViewTests`**, a generic model with aliased types, has an unknown cause.
  - **What happened.** The consumer's `dotnet build` ended non-zero with no output. The
    test does not report the exit code, so the record cannot tell a failed start of a
    process from a kill.
  - **A weakness of the test.** Its fixed bound of two minutes for each command was
    reached under heavy load, and its `Dispose` then hid the timeout behind an
    `IOException`.

## Open

- [Q68 and Q69](../../open-questions-answered.md) are decided by the planner with S25, together
  with Q67.
- [Carried to S25](s25.md), with the planner's disposition:
  - the p99 row of the follow-up of S24B;
  - `SdkTypedViewTests`, whose exit code, output and timeout are to be reported before it
    is run under load again;
  - `HeadroomOnManyProcessorsTests`, whose cause is named but not proven.
