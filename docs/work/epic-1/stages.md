# Stages

## Stage 0. Ground

- [S01 · Assemblies, package ownership and the default lane](sprints/s01.md)

## Stage 1. Schema

Both sprints work in the contract assembly and need no engine.

- [S02 · Schema: identities, text policies and enums](sprints/s02.md)
- [S03 · Schema and values: owned types, collections and references](sprints/s03.md)

## Stage 2. One node, in memory

- [S04 · Arena](sprints/s04.md)
- [S05 · Root layout and values](sprints/s05.md)
- [S06 · Reads and writes of one entity](sprints/s06.md)
- [S07 · Every key type and declared value](sprints/s07.md)
- [S08 · Enumeration under change and the growth of the index](sprints/s08.md)
- [S09 · Write coordinator and write limits](sprints/s09.md)
- [S09, part 2 · The write path after a proven source](sprints/s09-part-2.md)

## Stage 3. Master and children

- [S10 · A child loads the database](sprints/s10.md)
- [S11 · A child loads under writes and follows the master](sprints/s11.md)
- [S12 · Writes through a child, sessions; the placeholder is removed](sprints/s12.md)

## Stage 4. Indexes and batches

**The stage, S13 to S17, was approved by the owner on 18 November 2026, as the planner
relays.** Its contract was the public contract that stood then: `StringStorage`,
`set.Index(name)`, `Find` and `FindAsync`, `IndexKey`, `IndexBound`, unique indexes and
`ILatticeWriteBatch` were in it, with documentation, samples and skipped tests, from the
approval of the plan. `FindAsync` was removed in [S33F part 5](sprints/s33f.md), when a search
became synchronous. The internal types and members of each sprint are written
in its contract step, after its study, and reviewed in the sprint, as in S10 to S12.
What changes something the owner approved comes back to him inside the stage: the
structure of secondary indexes with the fate of `Arc.Collections`, and the form of
`IndexKey` and `IndexBound` if a measurement changes it, both in S14. The planner's pass
over the open questions on the same day found none that the stage touches: Q31 and Q33
are decided with S24; of Q35 the open points are 4 (S20), 5 (S37) and 7 (S18, S19); Q40
is S26 to S36; [Q52](../open-questions.md#q52-does-the-write-path-need-the-parallel-form) retains serial preparation after S28.

- [S13 · Text entries and Dictionary strings](sprints/s13.md)
- [After S13 · Findings of the outside review](sprints/after-s13.md)
- [S13R, part 2 · Refactoring that owes a measured figure](sprints/s13r-part-2.md)
- [S14 · Secondary indexes and exact search](sprints/s14.md)
- [S14, part 2 · The cost of index upkeep and of a search](sprints/s14-part-2.md)
- [S15 · Ranges, order, paging and the binding rules](sprints/s15.md)
- [S16 · Unique indexes](sprints/s16.md)
- [S17 · Atomic write batch](sprints/s17.md)

## Stage 5. The full type model and access

**The record of S17R** (closed on 23 November 2026; its entries are W1 to W5 of the
[refactoring backlog](../refactoring-archive.md), the architect's review after S17). It was
coordinated by the eighth coordinator of the epic, who stays for the sprints of the night
by the owner's word in the planner's session, not replaced at this boundary. The
implementer and the narrow reviewer ran at Opus 5.5 high. Five commits, one entry each, W5
the commit of comments and documents; no assertion changed and no test was removed, which
the coordinator and the reviewer checked line by line. The JIT listings of the callers each
entry names, a Release driver over the public API with tiered PGO off, its engine compared
with the tree's build, are kept outside the repository: W1 makes three calls fewer on an
insert and on a delete into an Int64 index (`TopUpIndexes` 4 → 3, `OrderedTree.TryReserve`
5 → 4, `NodePool.TopUp` 4 → 3, `Trim` 5 → 4), while `NodePool.AfterPublication` is no
longer inlined into the tree's (one call more a publication) and `LeftAfterMove` grows from
680 to 895 bytes with no call; W3 takes the frame of the single path from 168 to 96 bytes;
W2 leaves the path that succeeds as it was and makes fewer calls in the preparations of a
child; W4 leaves the writers of the delivery identical. The review took one round: no P1,
no P2, 2 P3 (two comments that cited what no longer said it) and P4s, of which one sentence
at the root of `OrderedTree` was taken; the fix, comments only, was read by the
coordinator. The hardest part to follow, by the reviewer: that the height and the room the
pool keeps are never stale, which holds because every store to the root and the height of
the tree sits in `Insert`, `Remove` or `Rewrite`, each ending in `AfterPublication`; a
comment there now says so. Every suite at the head: 3,215 tests, 3,086 passing and 129
skipped, in Debug and in Release. No start of the machine: the figures are owed to the
start of S18, on `index-writes` with 3 and 6 indexes, `unique-writes` lines 1 to 3 and
`following-children`; if `index-writes` falls, the first remedy to try is to inline
`NodePool.AfterPublication` again.

**The record of the search by index against a model** (closed on 24 November 2026; tests
only, beside S17R and S18). The owner asked on 23 November 2026 whether the search by index
is tested close to completely for correctness across the types of a part. An audit of the
tests found equality close to complete for every type, and order and range held against a
model only for Int32, Int64 and String. This work adds one differential test of a search
against a sorted list in memory: the shared model in `Moltaro.Lattice.TestSupport/Indexes`,
the tests in `Moltaro.Lattice.Tests/Indexes/Model`, `Scalars`, `Composites` and `Unstored`. It was coordinated by
the eighth coordinator of the epic; the implementer ran at Opus 5.5 high, its one reviewer
at xhigh, no breaker.

- *What it covers.* Every scalar type that can be a part, nullable and never null, 400
  entities a cell (at least 4 leaves at the narrowest entry), seeded values and the edges of
  each type (zero, NaN in three forms and the empty text stored beside the nulls); the exact
  search of every stored value and of values never stored; ranges with every kind of bound,
  on, between and beyond stored values; both directions; pages by Offset and Limit with
  `HasMore`, an Offset at the end and past it included; through a class and by name; on a
  master and on a child, which builds its index once from the load and once while
  following. Composite keys of three and four parts of mixed widths, a fixed part after a
  text part included, with every count of leading parts and a range after them. The path of
  a single never-null part of eight signed bytes (`IndexOrder.OneNumber`) has a test of its
  own. A Reference part and a part on a path into an owned value are written and skipped
  with the shared reason. The two older oracles became the one model, and no assertion
  changed.
- *Mutants killed by hand,* each made in the engine of a copy and restored: an order of
  signed or unsigned numbers read the other way, an exclusive lower bound taken as
  inclusive, nulls at the wrong end and a reverse walk started before them, a comparison
  without case that does not map a non-ASCII letter or a surrogate pair, a separator one
  entry off, `HasMore` true after a full page, a Decimal ordered by its scale, the UTF-8
  order around the surrogates, a zero fixed part or a NaN taken as null, an offset past a
  text part one byte off. An inner node splits only in the composite of four parts.
- *What stays empty, and why.* Leading parts for Int8, UInt8, UInt16, UInt64, Float32,
  TimeOnly, TimeSpan, Enum and Flags, which are a part of no composite key of the tests;
  Boolean ranges whose bounds are only stored values, since it has no value between or
  beyond false and true; negative values on the eight-byte path for DateTimeOffset and
  TimeOnly, whose ticks are never negative; Reference and owned paths, skipped until S18
  stores them; text that is not normalized; text with Dictionary storage in the model
  (`TextKeySearchTests` keeps its equality); trees of three levels.
- *Review:* two rounds. Round 1: no P1; one P2 (the nullable cells held back the values
  that share a null's bytes or its edge of the order, so a mutant that took a zero part or
  a NaN for null passed the model) and four P3 (no fixed part after a text part, an id check
  that named nothing, no page past the end, the folder). Round 2: every finding closed. The
  hardest part to follow, by the reviewer: which searches a cell makes, assembled from four
  members of `ModelSearches` and the comments of the runs.
- *No defect of the engine was found.* The tests add about 25 to 35 seconds to a Debug run
  of `Moltaro.Lattice.Tests` and 10 to 15 in Release, under a minute, so no lane of their
  own. Every suite at the head: 3,274 tests, 3,142 passing and 132 skipped, the three new
  skips being the Reference and owned paths.

- [S18 · Owned values, Lists and references](sprints/s18.md)
- [S18R](sprints/s18r.md)
- [ARM64 follow-up after S18R](sprints/s18r-arm64-follow-up.md)
- [S19 · Maps and Sets](sprints/s19.md)
- [S20 · Partial updates](sprints/s20.md)
- [S20I · Investigate the Debug timeouts](sprints/s20i.md)
- [S20R · Refactor packed Map scalar pairs](sprints/s20r.md)
- [S21 · Protected views by name](sprints/s21.md)
- [S21I · Protected List traversal](sprints/s21i.md)
- [S22 · Typed protected views](sprints/s22.md)
- [S22C · Cancellation of a registered position wait](sprints/s22c.md)
- [S23 · Compaction and shrink](sprints/s23.md)
- [S23A · Evacuate nearly empty segments](sprints/s23a.md)
- [S24 · The memory budget](sprints/s24.md)
- [S24A · Budget ownership, withdrawal and dictionary growth](sprints/s24a.md)
- [S24R · Capacity wait and ownership cleanup](sprints/s24r.md)
- [S24B · Budget accounting by structure](sprints/s24b.md)
- [S24BR · Refactoring after S24B](sprints/s24br.md)
- [S25 · Reference fixture, managed reference, the memory gate](sprints/s25.md)
- [S25R · Refactoring after S25](sprints/s25r.md)
- [S25F · Full index leaves](sprints/s25f.md)
- [S25FR · Refactoring after S25F](sprints/s25fr.md)
- [S25L · One lifecycle of the instance](sprints/s25l.md)
- [S25C · Cancellation before dispatch](sprints/s25c.md)
- [S25LR · Refactoring after S25L](sprints/s25lr.md)
- [S25H · Context and secret retention](sprints/s25h.md)
- [S25N · Bounded delivery](sprints/s25n.md)
- [S25T · Forwarded write deadlines](sprints/s25t.md)
- [S25B · Batch disposal](sprints/s25b.md)
- [S25D · Local status](sprints/s25d.md)
- [S25K · Composite primary keys and open enums](sprints/s25k.md)
- [S25KR · Refactoring after S25K](sprints/s25kr.md)
- [S25W · Detect a silent master](sprints/s25w.md)

## Stage 6. Durability

The owner approved S25W, S26 and S27 separately. S27R changed no
contract. The [S28 contract](sprints/s28.md#public-contract-for-review)
now supports [restart from the journal](sprints/s28.md#restart-results).
The remaining stage is one sprint. Review and obtain owner approval
for its combined contract before implementation.

The [approved S27 contract](sprints/s27.md#public-contract-for-review) names the
provider option replacing `StorageConnectionString`. At the stage
checkpoint, evaluate [Q78](../open-questions.md#q78-fields-that-are-usually-null-still-take-their-whole-width)
before fixing the saved layout in S29. Measure read cost before
proposing any change to how absent fields are stored.

- [S26 · Operation identity and safe retry](sprints/s26.md)
- [S27 · Provider contract, PostgreSQL provider and Durable open](sprints/s27.md)
- [S27C · Finish pending writes when a caller cannot receive a notification](sprints/s27c.md)
- [S27R · Isolate write coordination](sprints/s27r.md)
- [S28 · Save, restart and replicate](sprints/s28.md)
- [S29 · Saved objects, background cleanup and recovery under failure](sprints/s29.md)

### Completing S25

The corrections from S25C through S25D, the key format of S25K and
the independent review and refactoring in S25KR are complete. The owner
approved the revised plan on 13 December. [S25W](sprints/s25w.md#record),
[S26](sprints/s26.md#record) and [S27](sprints/s27.md#implementation-record)
are complete. The owner confirmed the [process rules](../process.md#focus-and-evidence-of-a-sprint)
on 14 December after reviewing the three results.

### Three-sprint trial

| Order | What an application gains | Evidence needed to move on |
| --- | --- | --- |
| [S25W](sprints/s25w.md) | A child notices a silent master | Silent and half-delivered frames end in a bounded loss of connection. Local data stays readable. No ambiguous write becomes safe to repeat. |
| [S26](sprints/s26.md) | A caller can resolve a lost answer | Repeating one identity after a lost reply gives the original result, including a no-op delete. A different request cannot reuse it. |
| [S27](sprints/s27.md) | A Durable master can reopen a real PostgreSQL catalog | A new process recovers the same identity, history and schema. A concurrent master is refused. Report a first load measurement. |

S25W has its [approval](decisions.md#s25w-detection-of-a-silent-master).
[S26](sprints/s26.md) follows the owner's direction for all writes.
The owner approved the [S27 contract](sprints/s27.md#public-contract-for-review) on 14 December.
[S27R](sprints/s27r.md) separated coordinator responsibilities.
[S28](sprints/s28.md#one-restart-scenario) verified restart with a full
journal. Keep serial preparation and prioritize startup, reads and
delivery to children in [S29](sprints/s29.md). S33 and S34 cover bounded
delivery and reconnect. S25Q then adds both query features, S34E gives a
call to the store that hangs an end, and S34F ends the connections of a Faulted master,
before final verification. Keep the two historical
performance losses documented without opening a separate investigation.

- Before a measured change, pin the parent, candidate and second parent build,
  workload, order, warm-up, sample duration and decision rule. Rotate on ARM64.
  Compare reads, writes, allocations and retained memory on the paths affected.
  A refactoring needs no measured regression. Resolve uncertain comparisons
  before accepting a simplification. Keep the S25L control separate.
- Close locally after tests-first review, independent review, breaker where
  applicable and the complete local checks. Require build, windows, postgresql and arm64
  green before merge. Reopen on failure and fix the cause. Record status in
  the table and evidence in the owning brief before merge.

## Stage 7. Replication to release level

- [S33 · Bounded delivery and slow children](sprints/s33.md)
- [S34A · Advisory locks](sprints/s34a.md)
- [S33R · Lock budgets required, one timer rounding, the restart prototype built](sprints/s33r.md)
- [S33D · A failing probe and the documents after the review](sprints/s33d.md)
- [S33F · Review fixes, receipt cleanup and a simpler public contract](sprints/s33f.md)
- [S33G · A durable write refused for memory when its group is encoded](sprints/s33g.md)
- [S33H · A database name that a child checks against its master](sprints/s33h.md)
- [S33FL · Fixes of tests failing under load](sprints/s33fl.md)
- [S33FR · The write coordinator regrouped](sprints/s33fr.md)
- [S33C · Documents and the release workflow after the review of 21 December 2026](sprints/s33c.md)
- [S33S · No wait without an end at the store, at a peer or in a search](sprints/s33s.md)
- [S33E · Every read ends under writes that never pause](sprints/s33e.md)
- [S34B · A write's deadline decides its admission; re-armed timers; receive deadlines](sprints/s34b.md)
- [S34L · The listener and the deadline of a handshake](sprints/s34l.md)
- [S34 · Reconnect, reload and a restarted master](sprints/s34.md)
- [S34T · One clock, an address of its own and a settled state for every test](sprints/s34t.md)
- [S25Q · Several values and several indexes in one search](sprints/s25q.md)
- [S34E · A call to the store that does not return](sprints/s34e.md)
- [S34F · A Faulted master ends the connections of its children](sprints/s34f.md)
- [S34G · A close always ends, and a told outcome is told once](sprints/s34g.md)
- [S34R · A running Durable master in one place](sprints/s34r.md)

## Stage 8. The application's own tables

An application whose data lives in its own PostgreSQL tables reads it from memory on every node, and finds it
by any member of a collection. Planned on 1 January 2027
([why](decisions.md#the-new-order-of-1-january-2027)). The owner approves the contract of S43 by itself, and those of
S44 and S45 together.

- [S43 · An entity is found by a member of its collection](sprints/s43.md)
- [S44 · A master keeps the application's tables in memory](sprints/s44.md)
- [S45 · A caller waits until its own change is in memory](sprints/s45.md)
- [S35 · Cluster verification](sprints/s35.md)

## Stage 9. Release gates

**Carried from the planning of observability (Epic 3, R4), 19 November 2026.** A
measurement must not put a shared write on the read path: what a read contributes is
either read from state the engine keeps anyway when a collector asks, or kept per thread
and summed on request. An instrument that needs a counter incremented by every read on
one cache line is not built.

- [S42 · Close](sprints/s42.md)

The load gates, restore, migration and the diagnostic service are in [Epic 3](../epic-3/README.md).
