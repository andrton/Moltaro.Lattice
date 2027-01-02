# Epic 1: Core

**The plan changed on 1 January 2027.** The epic now ends with what an application needs that keeps its
own PostgreSQL tables in memory, such as a warehouse and its catalog: [S43](sprints/s43.md),
[S44](sprints/s44.md) and [S45](sprints/s45.md). What serves only data that Lattice itself stores moved to
[Epic 3](../epic-3/README.md). [Why](decisions.md#the-new-order-of-1-january-2027).

**State of `main` · 2 January 2027.** Done through [S34G](sprints/s34g.md#record): a durable
master in PostgreSQL that starts fast from a saved base and recovers under failure
([S29](sprints/s29.md#record)), bounded delivery to children ([S33](sprints/s33.md#record)),
advisory locks ([S34A](sprints/s34a.md#record)), the refactoring after them, and the fixes of the review of
18 December with receipt cleanup and a simpler public contract ([S33F](sprints/s33f.md#record)),
writes that a durable master no longer refuses for memory when it encodes them ([S33G](sprints/s33g.md#record)),
a database name that the application sets, which a child checks against its master and a durable
store keeps ([S33H](sprints/s33h.md#record)), the fixes of the tests that failed under load,
with a master whose sends to its children never wait for a write ([S33FL](sprints/s33fl.md#record)),
the write coordinator and the journal regrouped after [the review](decisions.md#the-review-of-18-december-2026)
([S33FR](sprints/s33fr.md#record)), the documents and the release workflow after the review of
21 December ([S33C](sprints/s33c.md#record)), an end to every wait that review found at the store, at
a peer and in a search ([S33S](sprints/s33s.md#record)), an end to every read under writes that
never pause, with a pass that returns what was present at its start ([S33E](sprints/s33e.md#record)),
a write that its own deadline admits, with receives that end only after a time without a byte
([S34B](sprints/s34b.md#record)), a master that listens at every address of its
machine that its name stands for and ends a connection that does not say who it is
([S34L](sprints/s34l.md#record)), a master that notices a child gone silent and passes its locks on
([S34, part 1](sprints/s34.md#record)), positions and revisions that name the leadership they were written under, with a
master that stops on a store that lost anything it saw confirmed ([S34, part 2](sprints/s34.md#record)),
a slow or failing transfer to PostgreSQL that ends with the true outcome
([S34, between parts 2 and 3](sprints/s34.md#between-parts-2-and-3--the-end-of-a-slow-transfer)),
the data of one load held as one object ([S34, part 3](sprints/s34.md#part-3--moves-only)), a child that
connects again by itself and goes on while its master holds what it lacks
([S34, part 4A](sprints/s34.md#part-4a--a-child-connects-again-and-goes-on)), one that otherwise loads again
in place, while its reads wait ([S34, part 4B](sprints/s34.md#part-4b--a-child-reloads-in-place)), a load that may take
as long as it needs while the application writes ([S34, part 4C](sprints/s34.md#part-4c--a-load-may-take-as-long-as-it-needs)), and a
write that is reported as successful only once the synchronous standby has it, where PostgreSQL requires one, with a
master that stays Ready while that standby is away ([S34D](sprints/s34d.md#record)), searches by a set of values and by
conditions on several indexes, with reads by the full key of a unique index ([S25Q](sprints/s25q.md#record)), a
stated time in which a commit, an open and a close end although PostgreSQL never answers
([S34E](sprints/s34e.md#record)), a master whose children hear of its fault at once, with the true outcome of every
write they sent it ([S34F](sprints/s34f.md#record)), a close that ends and lets the store go whatever failed before it, but for
one want of memory that its record names ([S34G](sprints/s34g.md#record)), and a search by a member of a collection and by
the beginning of a text, with a count of the matches ([S43](sprints/s43.md#record-of-part-1)).
The [status](#status) lists every sprint, and the [current contract](contract-today.md) and the
[architecture](../../design/architecture.md) say what exists. The [architect's review](../refactoring.md#architects-review-after-s34f-2-january-2027)
of the work since 18 December is done, and the faults it met are mended. Its refactoring
is done too ([S34R](sprints/s34r.md#record)), and so is the short one after [S43](sprints/s43.md), [S43R](sprints/s43r.md#record). Next is [S44](sprints/s44.md).

## Goal

The engine replaced the original managed placeholder in S12. The first production
milestone requires PostgreSQL durability and replication to 5–10 children within
the memory and latency targets. It is for applications that keep a read-dominated working
set in memory on every node and need writes that are durable, ordered and atomic.

Since 1 January 2027 it is also for applications whose data stays in their own PostgreSQL tables, and
that is the use the epic finishes first: Lattice holds a copy of those tables in memory on every node, finds
an entity by any member of its collections, and a caller can wait until its own committed change is there.

The [product status](../../../README.md#status) lists what works in each mode.

## Scope

The scope is not decided in this document. The engine design was accepted on 14 November
2026; this plan orders it and gives every part an owner.

| Document | What the plan takes from it |
| --- | --- |
| [Planning handoff](../../design/planning-handoff.md) | Required behavior, what is outside the milestone, the production gates |
| [Milestone 1 engine contract](../../design/milestone-1-engine-contract.md) | Component owners E01–E08, physical layouts, limits, the reference fixture, the verification table |
| [Decision register](../../design/questions.md) and [decision records](../../decisions/README.md) | What was agreed and why |
| [Performance requirements](../../design/performance-requirements.md), [prototype evidence](../../design/prototype-evidence.md) | The targets, and what the experiments did and did not prove |

**Included.** One database per instance; a master that is embedded or hosted; Durable
persistence through a public provider contract with PostgreSQL, and
explicit MemoryOnly; MemoryOnly children over TCP. The
accepted schema and type model with owned trees, List, Map, Set, Binary and references by
key. Typed access and access by name, owned copies and protected read-only views. Native
storage with bounded allocation, compaction and explicit memory-pressure outcomes. Primary
and declared secondary indexes, unique indexes, index search. Complete writes, explicit
partial updates, expected revisions, the atomic write batch. Operation identities and safe
retry. Journal, saved base, recovery. Session consistency. Indexes over the members of a collection.
The application's own tables as the source of the data. The release checks that
[Acceptance](acceptance.md) keeps in this epic.

**Outside this milestone.** The [SQL Server provider](sprints/s31s.md) is
deferred until after the first release. Restore into a new history, schema migration by an offline tool,
conditions of a batch, the diagnostic service and the load gates are in [Epic 3](../epic-3/README.md) since
1 January 2027. A query language, its parser and planner; joins; automatic
index choice; snapshots across calls; taking part in an external
transaction; lazy conversion of mixed schemas; generic continuation by the last key;
manual maintenance commands, CLI or GUI; a message broker. A partition layer and the
election or promotion of a master are not part of the design at all. Nothing else is left
out: an accepted feature that is hard is scheduled, not deferred.

**Not part of this epic.** The stores of [Epic 2](../../design/identity-stores.md). That package
adapts to the engine and does not set its scope. Its skipped tests, including Microsoft's
specification tests, become a check of the finished engine when Epic 2 runs.

## Sprints

### Rules for every sprint

- The [development process](../process.md) applies. On the full track one implementer puts
  the contract into code and writes the tests in commits that come before any of its
  implementation; the reviewer and the breaker give the independent view.
- A sprint on the full track has its own branch, `epic-1/sprint-NN-name`, cut from
  `main` and merged back when the sprint closes, as [branches and releases](../branches.md)
  says; the light sprint S01 uses a light-track branch. One sprint runs at a time, except S43, which ran
  beside S34E to S34G, and S43R ([beside the main line](#beside-the-main-line)). `main` stays green after every merge: what is not implemented refuses and
  its tests are skipped.
- Use the accepted decisions and amendments at the sprint's starting
  revision. If a guarantee changes, reconcile the affected plan before
  starting work.
- The briefs of S02 to S12 name their types and members exactly, under "Types and
  members"; the owner approves them with the plan, and the implementer of the sprint puts
  them into code as written. A later brief says what its contract must be able to do, and the
  planner writes its types and members before its stage begins: S13–S17, S18–S25,
  S26–S29, S33–S35, S43–S45. The owner approves the contract of each stage before its
  first sprint, as the [development process](../process.md#the-plan) says. For stage 5 he
  approves it in two parts (the owner, 23 November 2026): S18 and S19 together, which add
  no type and no member, so that S18 does not wait; then S20, S21 and S22 together,
  written and checked as one, before S20. S23 to S25 add none.
  See [remaining approvals](stages.md#stage-6-durability).
- A feature is delivered for entity classes and for records by name in the same sprint.
- From S12 on, a sprint that changes what is stored also delivers what a child needs:
  the transfer of the new structure in the initial load, its live application, and a
  test in which a child loads it and follows changes to it. From S29 on, the same holds
  for the saved base, the journal and recovery.
- A sprint that adds a public behavior adds or extends its sample.
- A timeout or a limit that an application can observe is an option with a default,
  never a constant in the code. It becomes an option in the sprint that owns the
  mechanism, with the starting value of the
  [engine contract](../../design/milestone-1-engine-contract.md#initial-bounded-settings),
  and all options are validated together at open.
- A departure from a rule of `AGENTS.md` is approved by the owner, entered in
  [exceptions to the rules](../exceptions.md) when it is approved and moved to **In force**
  there by the change that introduces it.
- The physical specification is not repeated here. A brief names the section that owns it.
- A verification sprint is on the full track: its implementer writes the scenarios and
  the harness in step 1 and then fixes what they expose.
- A test that only asserts that a feature is not implemented, such as
  `Search_is_not_implemented_yet`, is removed by the implementer in step 1 of the sprint
  that implements the feature. "Assertions unchanged" speaks of the tests of the
  behavior.
- An acceptance item that says what the code must not do — hold a lock across an `await`,
  perform I/O inside publication, run user code inside a gate — is checked by the two
  reviews of the sprint, and by a test where the brief names one.

### Dependency order

```text
S01 ground
 └─ S02 schema ── S03 schema of owned values and collections
     └─ S04 arena ── S05 root layout ── S06 one entity ── S07 key types
         └─ S08 enumeration, index growth ── S09 coordinator
             └─ S10 child loads ── S11 child follows
                 └─ S12 child writes, sessions; placeholder removed
                     └─ S13 text entries ── S14 exact search ── S15 ranges, binding
                         └─ S16 unique ── S17 write batch ── S18 owned values, lists
                             └─ S19 maps, sets ── S20 partial updates
                                 └─ S21 views by name ── S21I List traversal ── S22 typed views
                                     └─ S22C position-wait cancellation ── S23 compaction ── S23A segment evacuation
                                         └─ S24 memory budget ── S24A budget corrections ── S24R budget refactoring ── S24B budget by structure ── S24BR ── S25 memory gate ── S25R ── S25F full index leaves ── S25FR ── S25L one lifecycle ── S25C ── S25LR ── S25H ── S25N ── S25T ── S25B ── S25D ── S25K composite keys ── S25KR ── S25W silent master ── S26 operation identity
                                             └─ S27 provider ── S27C completion ── S27R coordinator ── S28 save, restart and replicate
                                                 └─ S29 fast start, one durable transaction, saved base, recovery under failure
                                                     └─ S33 bounded delivery ── S34A advisory locks ── S33R ── S33D ── S33F review fixes, receipt cleanup, simpler contract ── S33G encoding refusals ── S33H database name ── S33FL load failures ── S33FR
                                                         └─ S33C documents, release workflow ── S33S waits with an end ── S33E reads that end ── S34B deadlines ── S34L listener ── S34 reconnect ── S34D synchronous standby ── S34T test causes ── S25Q several values and indexes ── S34E a store call that hangs ── S34F children of a Faulted master ── S34G a close that ends ── S34R
                                                             ├─ S43 members of a collection (beside S34E to S34G) ── S43R
                                                             └─ S44 the application's tables ── S45 waiting for a change ── S35 cluster ── S42 close
```

Why this order:

- **One vertical slice first.** S04–S12 take scalar entities from native memory to a
  child over TCP. It ends the life of the placeholder early; from then on every feature
  is tested only through the public API, on both roles.
- **The coordinator before anything that commits.** Its commit stage has a storage step
  from the start, which completes at once in MemoryOnly. Replication reads the published
  stream and does not care whether the commit was durable, so it can come before
  PostgreSQL without rework.
- **Text entries before secondary indexes.** An index shares text through stable text
  entries.
- **The full type model before persistence.** The journal, the applier
  and the operation fingerprint all encode ordered commands; built after S20 they see the
  whole vocabulary once. The wire format starts in S11 with complete writes and gains
  each command in the sprint that adds it. It also lets S25 measure the memory gate on one node before the
  second half of the epic.
- **Operation identities before PostgreSQL.** The durable commit transaction is defined
  by the receipt protocol: admission first, then effects and outcome together.
- **One provider for the first release.** [Q09.6](../../decisions/persistence-backends.md#a-public-provider-contract-and-a-second-provider)
  keeps the contract public. Shared conformance tests use only the contract.
  PostgreSQL runs them from S27. The engine owns formats, recovery and
  cleanup policy. Deployment, driver and database-specific checks stay in
  the provider. A later provider must run the same suite.

- **The first user before the rest.** S43 to S45 are what an application needs that has its data in its
  own tables. Restore, migration and the load gates serve data that Lattice stores, and come after it, in
  [Epic 3](../epic-3/README.md).
- [Epic 2](https://github.com/andrton/Moltaro.Lattice/blob/b26e0ee4e45f28effb1dd74c241d63134aac1624/docs/work/epic-2/README.md#beside-epic-1) runs beside this epic, by rules of its own that keep it
  out of the engine.

### Beside the main line

S43 ran while S34E to S34G were finished, by another coordinator in a worktree of its own. It worked on the
indexes and on how a write keeps them; S34E to S34G worked on the calls to the store, on open and close, and on
the connections of children. What both touched was merged by the later one. They shared the rented machine, one
series at a time. The study and the contract of S44 and S45 were written in the same time. S44 itself waits for
S34R: it changes how a master opens and ends, as S34R does. S43R follows S43 and may run beside S34R, but for its
last two entries, which touch the same files.

### Status

| Sprint | Result | Track | Status |
| --- | --- | --- | --- |
| [S01](sprints/s01.md) | Assemblies, package ownership, the default lane | Light | Done |
| [S02](sprints/s02.md) | Schema: identities, text policies, enums | Full | Done |
| [S03](sprints/s03.md) | Schema and values: owned types, collections, references | Full | Done |
| [S04](sprints/s04.md) | Arena | Full | Done |
| [S05](sprints/s05.md) | Root layout and values | Full | Done |
| [S06](sprints/s06.md) | Reads and writes of one entity | Full | Done |
| [S07](sprints/s07.md) | Every key type and declared value | Full | Done |
| [S08, part 1](sprints/s08.md) | The protection of reads: reads by key scale with threads | Full | Done |
| [S08, part 2](sprints/s08.md) | Enumeration under change and the read limits | Full | Done |
| [S09](sprints/s09.md) | Write coordinator and write limits | Full | Done |
| [S09, part 2](sprints/s09-part-2.md) | The write path after a proven source | Full | Done |
| [S10](sprints/s10.md) | A child loads the database | Full | Done |
| [S11](sprints/s11.md) | A child loads under writes and follows the master | Full | Done |
| [S12](sprints/s12.md) | Writes through a child, sessions; the placeholder is removed | Full | Done |
| [S13](sprints/s13.md) | Text entries and Dictionary strings | Full | Done |
| [After S13](sprints/after-s13.md) | The fixes after the outside review | Full | Done |
| S13R, part 1 | Refactoring that owes no measured figure | Full | Done |
| [S13R, part 2](sprints/s13r-part-2.md) | Refactoring that owes a measured figure | Full | Done |
| [S14](sprints/s14.md) | Secondary indexes and exact search | Full | Done |
| [S14, part 2](sprints/s14-part-2.md) | The cost of index upkeep and of a search | Full | Done |
| S14R | Refactoring after S14: structure only | Full | Done, in two parts, on 21 November 2026 ([refactoring backlog](../refactoring-archive.md), its order) |
| [S15, part 1](sprints/s15.md) | The walk: leading parts, ranges, both directions, Offset and Limit, at most once | Full, critical | Done on 21 November 2026 |
| [S15, part 2](sprints/s15.md) | The binding rules | Full | Done on 21 November 2026 |
| S15R | Refactoring after S15 | Full | Done ([refactoring backlog](../refactoring-archive.md), its order) |
| [S16](sprints/s16.md) | Unique indexes | Full | Done on 22 November 2026 |
| S16R | Refactoring after S16 | Full | Done on 22 November 2026 ([refactoring backlog](../refactoring-archive.md), its order) |
| [S17, part 1](sprints/s17.md) | The reservation of a publication and a child's transaction checked on the state it leaves | Full, critical | Done on 22 November 2026 |
| [S17, part 2](sprints/s17.md) | A batch exposed whole, its commit on a master, unique values on the final state, the waits | Full, critical | Done on 23 November 2026 |
| [S17, part 3](sprints/s17.md) | A child applies a batch; a batch through a child | Full, critical | Done on 23 November 2026 |
| S17R | Refactoring after S17 | Full | Done on 23 November 2026 ([refactoring backlog](../refactoring-archive.md), its order) |
| [S18](sprints/s18.md) | Owned values, Lists and references | Full, critical | Done on 24 November 2026, in three parts; its Measured line taken after the close |
| [S19](sprints/s19.md) | Maps and Sets | Full, critical | Done on 24 November 2026, in three parts |
| [S20](sprints/s20.md) | Partial updates | Full, critical | Done on 24 November 2026, Coordinator 11 |
| [S20I](sprints/s20i.md) | Investigate the Debug timeouts | Investigation | Done on 25 November 2026. Historical causes remain open |
| [S20R](sprints/s20r.md) | Packed Map scalar pairs in owned reads and whole writes | Refactoring | Done on 25 November 2026. [ARM64 measured with S21](../refactoring-archive.md#r2-fixed-scalar-pair-comparison) |
| [S21](sprints/s21.md) | Protected views by name | Full, critical | Done on 25 November 2026, Coordinator 12 |
| [S21I](sprints/s21i.md) | Protected List traversal | Full, critical | Done on 25 November 2026 |
| [S22](sprints/s22.md) | Typed protected views | Full | Done on 25 November 2026 |
| [S22C](sprints/s22c.md) | Cancellation of a registered position wait | Full, critical | Both parts done on 25 November 2026 |
| [S23](sprints/s23.md) | Compaction and shrink | Full, critical | Done on 26 November 2026 |
| [S23A](sprints/s23a.md) | Evacuate nearly empty segments | Full, critical | Done on 26 November 2026 |
| [S24](sprints/s24.md) | The memory budget | Full, critical | Merged at `895651e3`. Acceptance reopened after independent reproduction. [Original measurements](sprints/s24.md#s24--the-memory-budget) |
| [S24A](sprints/s24a.md) | Budget ownership, withdrawal and dictionary growth | Full, critical | Done on 26 November 2026. [Brief and acceptance](sprints/s24a.md#s24a--budget-ownership-withdrawal-and-dictionary-growth) |
| [S24R](sprints/s24r.md) | Capacity wait and ownership cleanup | Refactoring | Done on 26 November 2026. [Brief and verification](sprints/s24r.md#s24r--capacity-wait-and-ownership-cleanup) |
| [S24B](sprints/s24b.md) | Budget accounting by structure | Full, critical | Done on 27 November 2026. [Record and closing measurement](sprints/s24b.md#closing-measurement) |
| [S24BR](sprints/s24br.md) | Refactoring after S24B | Refactoring | Done on 30 November 2026. [Record and closing measurement](sprints/s24br.md#closing-measurement) |
| [S25](sprints/s25.md) | Reference fixture, managed reference, the memory gate | Full | Done on 4 December 2026. G1 is closed under the rule the owner set that day: the engine's bytes per entity are reported by component, and the ratio to the managed reference is reported without a threshold |
| [S25R](sprints/s25r.md) | Refactoring after S25 | Refactoring | Done on 5 December 2026. [Record](sprints/s25r.md#record) |
| [S25F](sprints/s25f.md) | Full index leaves (Q72) | Full, critical | Done on 5 December 2026. [Record](sprints/s25f.md#record) |
| [S25FR](sprints/s25fr.md) | Refactoring after S25F | Refactoring | Done on 7 December 2026. [Record](sprints/s25fr.md#record) |
| [S25L](sprints/s25l.md) | One lifecycle of the instance | Full, critical | Done on 8 December 2026. [Record](sprints/s25l.md#record) |
| [S25C](sprints/s25c.md) | Cancellation and ownership of queued child writes | Full, critical | Done on 12 December 2026. [Record](sprints/s25c.md#record) |
| [S25LR](sprints/s25lr.md) | Receiver setup and cleanup after S25L | Refactoring | Done on 12 December 2026. [Record](sprints/s25lr.md#record) |
| [S25H](sprints/s25h.md) | Opening context and error messages | Full, critical | Done on 12 December 2026. [Record](sprints/s25h.md#record) and [completed child opening control](sprints/s25n.md#child-opening-result) |
| [S25N](sprints/s25n.md) | Bounded delivery for MemoryOnly | Full, critical | Done on 12 December 2026. [Record](sprints/s25n.md#record), [pull request fixes](sprints/s25n.md#pull-request-verification), [owner acceptance of write costs and three unexplained failures](decisions.md#s25n-close-and-residual-risks), [follow-up in S28, S33 and S35](sprints/s25n.md#follow-up) |
| [S25T](sprints/s25t.md) | Finite outcome for forwarded writes | Full, critical | Done on 13 December 2026. [Approval](decisions.md#s25t-forwarded-write-deadline), [record](sprints/s25t.md#record), [measurements](sprints/s25t.md#arm64-comparison) and [mixed-load follow-up in S33](sprints/s33.md) |
| [S25B](sprints/s25b.md) | Release an abandoned batch | Full, critical | Done on 13 December 2026. [Approval](decisions.md#s25b-write-batch-disposal), [record](sprints/s25b.md#record) and [measurements](sprints/s25b.md#arm64-comparison) |
| [S25D](sprints/s25d.md) | Local status | Full, critical | Done on 13 December 2026. [Approval](decisions.md#s25d-local-status-and-maintenance-failures), [record](sprints/s25d.md#record), [polling cost](sprints/s25d.md#polling-results), [write comparisons](sprints/s25d.md#write-results-for-the-complete-change) and [diagnostics follow-up](../epic-3/sprints/s39.md) |
| [S25K](sprints/s25k.md) | Composite primary keys and open enums | Full, critical | Done on 13 December 2026. [Approval](decisions.md#s25k-key-values-and-open-enum-codes), [record](sprints/s25k.md#record), [performance exception for this sprint](sprints/s25k.md#performance-against-the-brief) and [final checks](sprints/s25k.md#final-checks-and-evidence) |
| [S25KR](sprints/s25kr.md) | Queued write tests and batch delete validation | Refactoring | Done on 13 December 2026. [Review](../refactoring-archive.md#after-s25k) and [record](sprints/s25kr.md#record). Paused at the owner's request |
| [S25W](sprints/s25w.md) | Detection of a silent master | Full, critical | Done on 13 December 2026. [Approval](decisions.md#s25w-detection-of-a-silent-master) and [record](sprints/s25w.md#record) |
| [S26](sprints/s26.md) | Operation identity and safe retry | Full, critical | Done on 14 December 2026. [Record](sprints/s26.md#record) |
| [S27](sprints/s27.md) | Provider contract, PostgreSQL provider and Durable open | Full, critical | Done on 14 December 2026. [Record](sprints/s27.md#implementation-record) |
| [S27C](sprints/s27c.md) | Close after a refused caller notification (Q87) | Full, corrective | Done on 14 December 2026. [Record](sprints/s27c.md#record) |
| [S27R](sprints/s27r.md) | Coordinator ownership and memory refusal (U1, U3) | Refactoring | Done on 14 December 2026. [Record](sprints/s27r.md#record) |
| [S28](sprints/s28.md) | Save, restart and replicate | Full | Done on 14 December 2026. [Results](sprints/s28.md#restart-results) |
| [S29](sprints/s29.md) | Fast start, one durable transaction per group, saved base from the arena, recovery under failure | Full | Done on 15 December 2026. [Record](sprints/s29.md#record) and [measurements](sprints/s29.md#measured-on-arm64) |
| [S29R](sprints/s29r.md) | Journal format in one place, short heads, provider connect | Refactoring | Done on 15 December 2026. [Record](sprints/s29r.md#record) |
| [S33](sprints/s33.md) | Bounded delivery and slow children | Full | Done on 17 December 2026. [Record](sprints/s33.md#record), [measurements](sprints/s33.md#step-4) |
| [S34A](sprints/s34a.md) | Advisory locks | Full | Done on 17 December 2026. [Record](sprints/s34a.md#record), [TCP measurements](sprints/s34a.md#tcp-measurements-17-december-2026) |
| [S33R](sprints/s33r.md) | Lock budgets required, one timer rounding, the restart prototype built | Refactoring | Done on 18 December 2026. [Record](sprints/s33r.md#record); [Architect's review after S33 and S34A](../refactoring-archive.md#after-s33-and-s34a) |
| [S33D](sprints/s33d.md) | A failing probe and the documents after the review | Light | Done on 18 December 2026. [Record](sprints/s33d.md#record) |
| [S33F](sprints/s33f.md) | Review fixes, receipt cleanup and a simpler public contract | Full | Done on 19 December 2026. [Record](sprints/s33f.md#record) |
| [S33G](sprints/s33g.md) | A durable write refused for memory when its group is encoded: the journal buffer reserved when a write is prepared, deleted IDs past the list read back from the journal ([Q93](../open-questions-answered.md)) | Full | Done on 19 December 2026. [Record](sprints/s33g.md#record) |
| [S33H](sprints/s33h.md) | A database name that the application sets and that a child checks against its master; a Durable store keeps the name it was created with | Full | Done on 20 December 2026. [Record](sprints/s33h.md#record) |
| [S33FL](sprints/s33fl.md) | Fixes of tests failing under load on main, before S33FR | Full | Done on 20 December 2026. [Record](sprints/s33fl.md#record) |
| [S33FR](sprints/s33fr.md) | The write coordinator's files regrouped ([B1](../refactoring-archive.md#after-s33-and-s34a)), the journal in a sub-folder ([B7](../refactoring-archive.md#review-of-18-december-2026)), MemoryOnly's own counter removed; one timer rounding ([B10](../refactoring-archive.md#after-the-last-review-round-of-s33f)) moved to S34 | Refactoring | Done on 20 December 2026. [Record](sprints/s33fr.md#record) |
| [S33C](sprints/s33c.md) | Documents and the release workflow after the review of 21 December 2026 | Light | Done on 21 December 2026. [Record](sprints/s33c.md#record); a ruleset, the environment `release` and its binding on nuget.org wait for the owner |
| [S33S](sprints/s33s.md) | No wait without an end at the store, at a peer or in a search | Full, critical | Done on 22 December 2026. [Record](sprints/s33s.md#record) |
| [S33E](sprints/s33e.md) | Every read ends under writes that never pause ([Q102](../open-questions-answered.md)) | Full, critical | Done on 22 December 2026. [Record](sprints/s33e.md#record) |
| [S34B](sprints/s34b.md) | A write's deadline decides its admission ([Q94](../open-questions-answered.md)); re-armed timers; receive deadlines | Full, critical | Done on 23 December 2026. [Record](sprints/s34b.md#record) |
| [S34L](sprints/s34l.md) | The listener and the deadline of a handshake | Full | Done on 23 December 2026. [Record](sprints/s34l.md#record) |
| [S34](sprints/s34.md) | Reconnect, reload and a restarted master; a master notices a silent child | Full | Done on 29 December 2026. [Record](sprints/s34.md#record). The owner answered its questions and approved its Acceptance on 21 December 2026 |
| [S34D](sprints/s34d.md) | A successful write is on the synchronous standby | Full, critical | Done on 29 December 2026. [Record](sprints/s34d.md#record) |
| [S34T](sprints/s34t.md) | One clock, an address of its own and a settled state for every test | Refactoring | Done on 30 December 2026. [Record](sprints/s34t.md#record) |
| [S25Q](sprints/s25q.md) | Several values and several indexes in one search | Full, critical | Done on 31 December 2026. [Record](sprints/s25q.md#record) |
| [S34E](sprints/s34e.md) | A call to the store that does not return ([Q108](../open-questions-answered.md#q108-what-does-a-master-do-when-a-call-to-its-store-never-returns)) | Full, critical | Done on 1 January 2027, in four parts. [Record](sprints/s34e.md#record) |
| [S34F](sprints/s34f.md) | A Faulted master ends the connections of its children ([Q111](../open-questions-answered.md#q111-does-a-faulted-master-keep-its-children-connected)); a child says why it has no master ([Q109](../open-questions-answered.md#q109-should-a-child-say-why-it-has-no-master)) | Full | Done on 2 January 2027. [Record](sprints/s34f.md#record) |
| [S34G](sprints/s34g.md) | A close that always ends, and a told outcome that is told once: the faults the [architect's review](../refactoring.md#architects-review-after-s34f-2-january-2027) and S34F named | Full | Done on 2 January 2027. [Record](sprints/s34g.md#record) |
| [S34R](sprints/s34r.md) | A running Durable master in one place (B31), the store's own work in the store (B11) | Refactoring | Done on 2 January 2027. [Record](sprints/s34r.md#record) |
| [S43](sprints/s43.md) | An entity is found by a member of its collection; text that begins with; a count of matches | Full, critical | Done on 2 January 2027, in two parts. [Record of part 1](sprints/s43.md#record-of-part-1), [of part 2](sprints/s43.md#record-of-part-2) |
| [S43R](sprints/s43r.md) | The short entries of the backlog in the folders S43 changed, and the probes of its breaker as tests | Refactoring | Done on 2 January 2027. [Record](sprints/s43r.md#record) |
| [S44](sprints/s44.md) | A master keeps the application's tables in memory and follows their changes | Full, critical | Not started. Its study is done and its contract approved on 1 January 2027. Begins after S34R |
| [S45](sprints/s45.md) | A caller waits until its own change is in memory | Full, critical | Not started. Its contract was approved on 1 January 2027 with that of S44 |
| [S35](sprints/s35.md) | Cluster verification | Full | Not started |
| [S42](sprints/s42.md) | Close | Full | Not started |

## Parts of this epic

- [Where the contract stands today](contract-today.md): what is in the contract and working after the last closed sprint, kept current by the coordinator.
- [Requirements](requirements.md): what the engine has to meet.
- [Acceptance](acceptance.md): how the milestone is accepted, with the measured results.
- [Decisions](decisions.md): the answers of the owner and of the reviews, and the choices made in the contracts.
- [Test lanes](test-lanes.md): the lanes of tests and measurements, and where each runs.
- [Stages](stages.md): the intro of each stage and the list of its sprints; the brief and the record of each sprint are in a file of its own under `sprints/`.
