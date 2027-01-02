# Exceptions to the rules

[AGENTS.md](../../AGENTS.md) owns the rules of the project. This document records every
place where the project departs from one of them: which rule, where, why, and until when.
It exists so that a departure is a decision somebody can find and question later, not
something a reader has to guess from the code.

## How an exception is recorded

- An exception is approved by the owner before it is used.
- It is entered under **Approved, not in force yet** when the owner approves it, moved to
  **In force** by the change that introduces the departure, and moved to **Ended** by the
  change that ends it.
- An entry names the rule in the words of `AGENTS.md`, the exact place of the departure,
  the reason the rule cannot be followed there, and what keeps the departure small.
- A temporary exception names the sprint or the event that ends it.

Some exceptions are also named in `AGENTS.md`, next to their rule, so that nobody takes
them for violations; this register gives each its reason and its bounds. A rule that is
replaced by another rule is reworded in `AGENTS.md` and is not recorded here.

## In force

### X1. The switches that hold back a child's replication and hand a held port to a master

| | |
| --- | --- |
| **Rule** | Tests use the public API |
| **Departure** | The tests of `Moltaro.Lattice.Tests` call an internal member that suspends the application of changes on a child. Two of them, a child opened before its master and the address a master reports, open the master through `EngineDatabase.Create` with `EngineTestInputs.Listener`, the socket of a port the test holds, which the master listens on in place of binding the port |
| **Why** | Waiting for a position can be tested deterministically only when the test decides when the child applies a change. Without the switch such a test would sleep and hope. A child opened before its master needs the address of the master before the master exists; a port the test frees for the master can still be lost before the master binds it, though it is a port of an address no other test uses: on Linux a socket that listens on every address takes the port on 127.n.x.y too, and `WildcardAddressTests` opens such sockets. The test then fails though nothing is wrong; the socket it holds cannot be lost |
| **Kept small by** | Two internal members, visible to the test project only. One does nothing but hold back application. The other only hands the master a socket already bound, and one helper, `TestData.OpenMasterAsync`, is its only user |
| **Since** | The first commit of the contract; the listener with Epic 1, sprint S29, approved by the owner |
| **Until** | Permanent |

### X2. Prototypes pin their own package versions

| | |
| --- | --- |
| **Rule** | Package versions are managed centrally in `src/Directory.Packages.props` |
| **Departure** | Each project under `src/Prototypes` may have its own `Directory.Packages.props` and lockfile |
| **Why** | A prototype is evidence for a decision. Its measurements belong to the package versions it ran on, and moving it to a newer version would change what was measured |
| **Kept small by** | Prototypes are outside the product solution and are never shipped |
| **Since** | The transfer of the design reference, 14 November 2026 |
| **Until** | Permanent |

### X3. Tests of engine mechanisms

| | |
| --- | --- |
| **Rule** | Tests use the public API |
| **Departure** | The three test projects of the engine reach inside it. `Moltaro.Lattice.Engine.Tests` tests internal types, and reads through `EngineDatabase.UnderWay()` what an instance has begun and not ended. `Moltaro.Lattice.PostgreSql.Tests` reads the provider's tables, sends a batch over a connection of the provider (`StoreConnection`) and arms fault points inside the engine. `Moltaro.Lattice.Cluster.Tests` arms fault points and damages a connection on purpose. Two programs that are never shipped have the same access: `Moltaro.Lattice.TestNode` arms fault points inside its own process, and `Moltaro.Lattice.Measurements` uses internal types of the engine and reads its counters. `Moltaro.Lattice.Engine.Tests` also addresses the reference fixture, an internal type of `Moltaro.Lattice.Measurements`, through friend access, and the harness of the memory gate in the same program: the read mix, the write and churn traces, the managed reference, the check of the machine, the reading of the single-node manifest, the driver's refusals, its arguments of the image build and of each container, the node's exit before it runs when its control group does not hold its limits (`NodeProgram.RunAsync`), the folder and the keeping of the reports of the nodes (`NodeJson.Take` and `Drop`), the conditions a node observes (`ObservedConditions`), the settling of the managed heap (`ManagedHeap.Settled`), the outcome of a failed operation (`LatencyRun.OutcomeOf`), the sizing of the latency recorder (`LatencyRun.Expected`) and the lateness of the wake-ups (`WakeUpLateness`), `EngineSide`, the footprint and its reading, the verdict of G1, the latency recorder and the report. The two unshipped assemblies `Moltaro.Lattice.Engine.Tests` and `Moltaro.Lattice.Measurements` have friend access to `Moltaro.Lattice` to bind probes for the internal Map and Set lookup |
| **Why** | Layout sizes, ownership and reference-count audits, allocator behavior and injected failures have no public surface, and the release checks of the engine require all of them. The first engine mechanisms also exist before any public call can reach them, and their tests have to be written first. The reference fixture is what every measurement and every gate is run on; a test has to state that it produces the same entities on every run, and the fixture belongs to the program that measures, not to a test project. The harness of the memory gate decides a gate: a test has to state that its load keeps the proportions of the fixture, that the reference holds the same data and answers the same reads as the engine, and that the check of the machine refuses a busy machine, before any figure is read; it belongs to the program that measures as well. The lookup needs a bound `IndexValue`, the same core holder the engine uses. The measurement binds it once outside the timed lookup |
| **Kept small by** | Each such test states an invariant written in a decision record or in the engine contract, never how the code happens to be built. Whatever can be stated through the public API is tested only there. A fault point is internal, does nothing unless a test arms it, and cannot be reached through the public API. Of the measurement program the tests address the reference fixture and, of the harness of the memory gate, the read mix, the write and churn traces, the managed reference, the check of the machine, the reading of the single-node manifest, the driver's refusals, its arguments of the image build and of each container, the node's exit before it runs when its control group does not hold its limits (`NodeProgram.RunAsync`), the folder and the keeping of the reports of the nodes (`NodeJson.Take` and `Drop`), the conditions a node observes (`ObservedConditions`), the settling of the managed heap (`ManagedHeap.Settled`), the outcome of a failed operation (`LatencyRun.OutcomeOf`), the sizing of the latency recorder (`LatencyRun.Expected`) and the lateness of the wake-ups (`WakeUpLateness`), `EngineSide`, the footprint and its reading, the verdict of G1, the latency recorder and the report. They assert only that the harness is correct, never a size or a time it reports. The two assemblies use the core friendship only to bind internal lookup probes |
| **Approved** | The owner approved the original exception with the plan of [Epic 1](epic-1/README.md) on 14 November 2026, the reference fixture on 15 November 2026, core friend access for the internal lookup probes on 24 November 2026, and the tests of the harness of the memory gate on 4 December 2026; the friend access of the provider's tests to the provider by the planner, 31 December 2026 |
| **Since** | Epic 1, sprint S01 creates the first of the projects and puts the exception into the text of `AGENTS.md`. The other projects and the two programs come with the sprints that create them. The core probe access comes with S19 |
| **Until** | Permanent |

### X5. The schema names one type of the access namespace

| | |
| --- | --- |
| **Rule** | Inside an assembly folders depend on each other in one direction (principle 11) |
| **Departure** | `LatticeValueDeclaration` in `Moltaro.Lattice.Schema` names `LatticeOwnedValue` of `Moltaro.Lattice.Access` as the `ValueType` of an Owned position, while the access namespace is built on the schema |
| **Why** | `ValueType` says what a record holds at a position, and for an owned value that is `LatticeOwnedValue`. A value needs its type, and the type says what holds the value, so one of the two has to name the other. Moving `LatticeOwnedValue` into the schema namespace would take the checking and copying of record values with it and part it from `LatticeRecord`; taking `ValueType` out of the schema would change a public member that the binding, the validation and the documentation of two sprints stand on |
| **Kept small by** | One reference, a `typeof`, in one place, with a comment. The schema calls no member of the access namespace and holds no object of it |
| **Approved** | By the owner, 14 November 2026 |
| **Since** | Epic 1, sprint S03 |
| **Until** | Permanent, or until `ValueType` leaves the schema for another reason |

### X6. Waits inside the engine that have no timeout

| | |
| --- | --- |
| **Rule** | Every wait has a timeout and honors cancellation; a timeout an application can observe is an option, never a constant (principle 9) |
| **Departure** | Waits of the engine of these kinds have no timeout. Waits for a step of a read: a read that finds every slot of the epoch table held waits for one (only a capture for the load of a child and the checkpoint have a token, which ends the wait); a read that meets an entity of a publication whose position is not published yet, between the stores of one write or any member of a batch, retries until the position is published, the instance has faulted, or the token of a capture or of the checkpoint is cancelled; a read by the full key of a unique index looks again while writes change the first of the two leaves it reads, inside its protection and with no fixed number of looks ([ordered index](../design/ordered-index.md#the-read-by-the-full-key-of-a-unique-index)); a write that resolves a refusal of the arena waits for the reads that hold retired memory; a close waits for the reads in progress. Waits of a write, before its dispatch, for other writes (since S09, part 2): for the lock of the writes, which is held for work in memory only; behind the latest earlier write of its entity that has not completed; prepared, in the queue, while a group is in the persistence step; deferred while a refused write is resolved; and, when the arena refused it, for every write admitted before it and for the writes prepared and unpublished while it holds back the preparation of later ones. A write whose unique value is claimed, or about to be freed, by a prepared and unpublished write of another entity waits for that one write (since S16). On a Durable master the end of a window in which the store answered and did not confirm, `PersistenceRecoveryTimeout` after the first failure, ends each of these waits of a write but the one for the lock ([S34D](epic-1/sprints/s34d.md)). A close waits for the writes admitted and for a persistence step in progress. Waits of the replication transport (since S10): [S25N](epic-1/sprints/s25n.md) ended the exceptions for sends by a master and its fixed shutdown grace. [S34](epic-1/sprints/s34.md) bounded each wait of the master for a byte of the child by the `PeerSilenceTimeout` of the master, for a child that loads from the end of its load on. From then until the child is Ready a send to it has no timeout of its own, since a child that builds its indexes reads nothing: its silence, the end of the build or a close of the master ends that wait ([S34](epic-1/sprints/s34.md), part 4C). [S25W](epic-1/sprints/s25w.md) bounded the master sender's idle wait and the Ready child's wait for each complete frame. [S25T](epic-1/sprints/s25t.md) bounded the child's queued writes, request sends and reply waits. [S33](epic-1/sprints/s33.md) bounded every send of a Ready child, a standalone Applied included, by its `SlowPeerTimeout`, started again by each part the socket takes. The idle sender of a child waits for a call or the follower at most until its next heartbeat is due ([S34](epic-1/sprints/s34.md)). A child whose arena refused a received change waits for the reads that hold retired memory, as a write does, with its close in the token. On a master a write a child forwarded waits for memory, for a slot or for a piece of its request only until half of the time its call had left ([S33](epic-1/sprints/s33.md)); while a piece waits, the master reads nothing more from that connection. All of these memory waits, the wait for a free protection slot and the read drain of close include protected viewers. The test switch that holds back a child's application waits for disposal, loss or close. A child that has been Ready tries to reach its master until it closes; `OpenTimeout` bounds each attempt, and `LongestReconnectPause` each pause between two. The pause before a master accepts again after its listening socket failed, which its close ends, is a constant of 100 ms ([S34L](epic-1/sprints/s34l.md)): a connection that comes meanwhile waits in the queue of the system for at most that long, which no application can tell from the network, so it needs no option. A child that loads the database again waits, before its old data goes, for the reads inside it, protected viewers included ([S34](epic-1/sprints/s34.md), part 4B) |
| **Why** | An owned copy holds its slot for an engine step. A protected viewer holds its slot for the duration of its callback. Five waits can last as long as a viewer runs: entry into a full slot table, reclamation for a write or the child applier under memory pressure, close, and the end of the old load of a child that loads again. The last one has no limit because memory cannot be taken from a viewer that reads it. It holds no lock and no thread, a close of the child ends it, the reads that wait meanwhile end by the `ReloadReadTimeout` of that reload, and the status of the child names it (`ViewCallback`). The caller must keep the callback short and avoid waiting, I/O and database calls ([Q06.2](../decisions/memory-and-access.md#q06.2-should-v1-expose-a-protected-view-to-application-code)). A read retrying a stamp in an unpublished change reports `Unavailable` if that publication fails and the instance becomes `Faulted`. Since S17 that wait lasts as long as the publication of a batch in memory and so grows with the batch; only a read that meets a member waits, and the record of S17 gives the figure for each size. A wait of a write for other writes ends when those writes end, and each of them ends — published, refused, cancelled before its dispatch or ended by a fault — within its own waits; a write that resolves a refusal waits only for writes that were in flight when it began, and no write admitted later prolongs it. A write that waits for a unique value waits for one holder, which waits only for its persistence step and never for its waiter, so there is no cycle; it holds nothing while it waits. Every such wait of a write but the one for the lock of the writes has the token of the write and is outside every lock; a token cancelled before the dispatch always ends the write as cancelled. The lock of the writes is held for as long as one write takes to be prepared and published in memory, milliseconds for an entity of 32 MiB, and it is not fair: a caller may be passed by others for about 100 ms, which the measurement of large writes in the document of Epic 1 states. These are waits of the kind taking a lock is, and the timeouts of principle 9 are for waits an application can make long. A timeout would turn a wait that always ends into a refusal under ordinary load, which the same principle forbids. The persistence step of MemoryOnly completes at once; the durable one gets its timeout with the first durable group (S28). A heartbeat needs no acknowledgement. How long a child builds its indexes depends on its database and not on its health, so no timeout tells a slow one from a dead one; its signs of life do. Until it is Ready it holds no lock and no request, and `PendingDeliveryByteLimit` bounds what is kept for it. |
| **Kept small by** | The [protected view protocol](../design/arena-protocol.md#protected-views) takes one epoch per session-ready callback. The epoch remains valid until return or exception. A write and a child's applier wait outside every lock. Each wait says in a comment why it ends, and the comment of the write coordinator lists the write waits |
| **Approved** | By the planner, 16 November 2026, with the brief of S08, part 1; reported to the owner at the close of that sprint. The waits of a write restated by the planner on the same day with the brief of S09 and again after its review, and by the coordinator on 17 November 2026 for the write path of S09, part 2; the resolution of a refused write is the planner's reading of decision O20, reported to the owner, as the amendment of Q14 in the decision on write admission says. The waits of the transport by the planner, 17 November 2026, in the brief of S10 (point 10 and the decisions after the study, point 5); the pauses by the coordinator at the review of S10; the waits of a stream by the coordinator at the review of S11, 18 November 2026; the wait of a forwarded write for its reply and the constant of a master's close by the planner, 18 November 2026, in the brief of S12 (the decisions after its study, points 4 and 10); the wait for a unique value by the planner, 22 November 2026, in the brief of S16; the wait of a read for the position of a batch by the planner, 22 November 2026, in the brief of S17. The four waits a protected viewer can hold were approved by the planner in S21 under the owner's lifetime decision of 23 November 2026. The wait of a reload for a viewer, the fifth of that kind, was approved by the planner on 25 December 2026, under the owner's word of 24 December on questions with a clear answer; the wait of a send to a child that builds its indexes on 27 December 2026, under the same word; the repeated looks of a read by a unique key on 31 December 2026 |
| **Since** | Epic 1, sprint S08, part 1 |
| **Until** | Permanent for the waits of reads and writes, for the wait of a reload for a viewer, for a send to a child that builds its indexes and for the pause of a master's accepts |

### X7. Preparing a wide primary key

| | |
| --- | --- |
| **Rule** | The contract must not force boxing, copying or an allocation per call on a read path |
| **Departure** | Constructing a fresh `PrimaryKey` of five or more parts for each lookup can allocate one owned array per key |
| **Why** | The same immutable key can serve a synchronous read, a deferred operation and a reference field. Borrowing the caller's buffer cannot provide that lifetime. A separate family of synchronous overloads would duplicate the lookup API |
| **Kept small by** | No allocation or boxing to prepare two to four parts. No allocation or boxing for lookup with a prepared key of any width. Include preparation in fresh-key measurements and report reuse separately |
| **Approved** | By the owner, 13 December 2026, for [S25K](epic-1/sprints/s25k.md#approved-public-contract) |
| **Since** | Epic 1, sprint S25K |
| **Until** | Revisit if a workload needs allocation-free construction of changing keys wider than four parts |

### X8. Capturing a composite reference

| | |
| --- | --- |
| **Rule** | The contract must not force boxing, copying or an allocation per call on a read path |
| **Departure** | A fresh non-null composite reference in `IndexKey.Equal` or an `IndexBound` endpoint may need one box of the whole `PrimaryKey`, up to 144 managed bytes per argument |
| **Why** | The argument can outlive its creation. Inlining four arbitrary parts in each slot would also widen every scalar search. See the [layout comparison](epic-1/sprints/s25k.md#secondary-search-argument-sizes) |
| **Kept small by** | Use the existing object slot. No per-part boxes, no new box for typed null, an existing box, binding or reuse. Keep scalar search sizes and direct primary-key lookup guarantees |
| **Approved** | By the owner, 13 December 2026, for [direct index access](../decisions/index-access.md) |
| **Since** | Epic 1, sprint S25K |
| **Until** | Revisit if changing composite references require allocation-free secondary search construction |

### X9. The PostgreSQL connection of an open that was ended

| | |
| --- | --- |
| **Rule** | A failed or cancelled open releases all resources before returning |
| **Departure** | An open that was cancelled, by its caller or by a close of the instance, or that ran out of its `OpenTimeout`, can return while its one connection still ends behind it. While the connection is being negotiated that lasts at most the connect `Timeout` of the driver, 15 s by default. Later, on a path gone silent, it lasts up to twice that `Timeout`, 30 s by default, over TLS and without, and the time the system takes to look up the host name. Over TLS it lasts longer when a send has stalled because the system's buffer for it is full: until the system gives the connection up, about 16 minutes on Linux with a silent network, and with a server process that had stopped it had not ended after 20. An open sends so much only when it creates a store with a very large schema. Until PostgreSQL has noticed the end, another open can hear that another master owns the store, and can be repeated |
| **Why** | Npgsql 10.0.3 [waits for the initial reply](https://github.com/npgsql/npgsql/blob/d3768398c17877b3a916c3c4d87e8e11698991fc/src/Npgsql/Internal/NpgsqlConnector.cs#L938-L941) without forwarding cancellation and [refuses close while connecting](https://github.com/npgsql/npgsql/blob/d3768398c17877b3a916c3c4d87e8e11698991fc/src/Npgsql/NpgsqlConnection.cs#L716-L718). Later it ends a connection only once the cancel request for its last command has ended, and over TLS once its goodbye has been sent ([engine contract](../design/milestone-1-engine-contract.md), "How a failure of the store ends"). An open that waited for that would not end at its deadline |
| **Kept small by** | Every other open that fails releases the store before it returns. Behind an open that was ended only its connection ends: the driver may send its request to cancel the last command, and no command of the open follows. A connection still being negotiated has run none and takes no leadership. A commit already on its way can still take effect. It leaves only what an open itself writes: a new leadership number, the state the master begins with, empty partitions of the journal, and in a new store its empty tables. None of it is data of an application. Only the server process of that connection could execute it, and while that process lives nobody else can lead. No automatic retry and no change to encryption. An infinite connect `Timeout` is refused |
| **Approved** | The first wording, for the negotiation alone, by the owner, 14 December 2026. Widened by the planner, 1 January 2027, and reported to the owner |
| **Since** | Epic 1, sprint S27; for a connection that has the store, sprint S34E |
| **Until** | Until the driver ends a connection promptly once a call on it is cancelled, in the initial exchange and later. Verify with the silent and late reply tests on a driver upgrade |

## Approved, not in force yet

None.

## Ended

### X4. An internal entry to the engine for its first tests

| | |
| --- | --- |
| **Rule** | Tests use the public API |
| **Departure** | The tests of the engine, and the scenario tests of `Moltaro.Lattice.Tests` when they run against the engine, open a database through an internal entry of the engine assembly instead of `LatticeDatabase`, and from there use only the public interfaces. One helper of the test project does the opening, for the placeholder and for the engine in turn |
| **Why** | Until the engine can do everything the placeholder does, the public entry point still opens the placeholder. The alternative is a switch between two implementations behind the contract, which the project does not want |
| **Kept small by** | Only the way a database is opened differs; every operation after it goes through the public interfaces |
| **Approved** | By the owner, 14 November 2026, with the plan of [Epic 1](epic-1/README.md) |
| **Since** | Epic 1, sprint S06 |
| **Until** | Epic 1, sprint S12, which switched the entry point to the engine, deleted the placeholder and removed the internal entry |
| **Ended** | 18 November 2026, with Epic 1, sprint S12: `LatticeDatabase` opens the engine and every test opens its database through it. The tests of the engine that need an internal member of the instance cast what `LatticeDatabase.Create` returns, under X3 |
