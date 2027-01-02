# Moltaro.Lattice

A schema-driven in-memory object database for .NET. Compact native storage,
master-coordinated writes and local read replicas, with PostgreSQL durability.

> **First production milestone · accepted design.** The public facade exists and opens
> the native engine. MemoryOnly supports writes and replication. A Durable master
> commits writes to PostgreSQL and on reopen loads its saved base, then the journal after it.
> The [repository README](../../README.md) says what works today.

<a id="purpose-and-boundaries"></a>
<a id="physical-foundation-before-implementation"></a>

## Engine and distribution

One instance owns one database: schema, data, indexes, strings and memory budget.
The same engine runs embedded in an application or in a dedicated service. The budget
charges complete native segment grants with their empty reserve and the backing arrays
of the engine's managed structures as they grow, covers small fixed bookkeeping by a
headroom computed at open from the schema, the options and the read slots of the host, and
charges every write unit by an estimate: a base for the unit, a constant for each member
and the lengths of what the unit holds of its input. An array a read may still hold, a
replaced directory or a replaced leaf or dropped branch of the text table, keeps its charge
until the reads have left (see
[the memory budget](storage-and-maintenance.md#the-memory-budget)). The master accounts for
its retained delivery blocks separately. See [capacity and ownership](milestone-1-engine-contract.md#initial-bounded-settings).

<!-- DIAGRAM:architecture -->

**Many callers, one authoritative master.** Application threads may submit writes
concurrently. Writes are prepared and published one at a time; when the persistence step is
slow, the writes that arrive meanwhile form short bounded groups that commit and publish
in order ([how a write is executed](write-path.md)). Children forward writes and apply the master's confirmed changes.
A node checks the structure of what a peer sends and that each fixed-width value is a
value of its type, and does not validate other field values again: [trust between the nodes of one database](../decisions/replication-and-hosting.md#trust-between-the-nodes-of-one-database).
Lattice has no second master and no node that accepts a write by itself: a child that
cannot reach the master cannot write, and goes on reading its own memory.

**Local reads.** How reads are protected while writes run: [epochs](epoch-protection.md). A ready child reads its own arena. PostgreSQL belongs to the Durable
master; children never connect to it. An embedded MemoryOnly master also works without
PostgreSQL or a child connection. Persistence mode is fixed when opening the instance:
Durable is the default for a master and requires a persistence provider.
MemoryOnly must be selected explicitly and is the only mode for a child.

A Durable master opens an exclusive session through
`ILatticePersistenceProvider`. The engine owns the versioned catalog,
which binds a database ID, history and the database name the store was
created with to the saved schema and checks their integrity. A supplied
definition must match the full saved representation, including names and
version, and the master's `DatabaseName` must be the stored one. The engine
checks the stored catalog before the provider advances the leadership
number, so an open refused for it leaves the store as it was. The provider holds the
catalog bytes and leadership until the engine closes the session.
Direct and forwarded writes use the same path. One transaction per
group, sent with its commit in one round trip, checks leadership and
persists the admission state, receipts, journal entries and counters
together: the receipt is the durable admission. After confirmation
the engine publishes the successful writes in position order. A semantic
refusal gets a receipt without advancing the position. Reopening restores
the original history from the saved base and the journal after the base
position, through the stored position and root counter, before a child can connect.

<a id="document-and-schema-model"></a>

## Objects and schema

Each entity type has a declared schema and one immutable primary key. A root owns its
nested values and collections. Key references connect independent entities into graphs
without foreign-key enforcement, cascades or automatic loading of a whole graph.

A **root** is one stored entity with everything it owns. The public contract calls it
an *entity*, and a *record* when it is accessed by name without a .NET class. A *child*
is a read replica.

- **Types:** fixed-width numbers, Decimal, Boolean, String, Guid, temporal values,
  Binary and numeric enum/Flags. Enums are closed by default. An open
  enum accepts every code in range. Null is allowed only where declared.
- **Keys:** one or more required fields in identity order. Each is an
  integer, a String or a Guid. An entity stores those fields once.
  A reference carries the entire key. Each String part keeps its
  declared comparison.
- **Collections:** List preserves order and duplicates. Map and Set enforce uniqueness
  without ordering guarantees. Owned complex values belong in List and Map values; Map
  keys and Set elements are simple values, not structures or collections.
- **Bindings:** typed .NET access and runtime access by schema share the same engine.
  A generated domain class is optional.
- **Evolution:** stable type/field identities and versioned layouts are required.
  A separate tool migrates a stopped store into a new one with the application's converters,
  and every child reloads; lazy mixed-format conversion is deferred.

## Memory and strings

Fixed fields stay together in the root, including fields flattened from its owned values.
Small strings and packed collections can be inline. Larger values use separate blocks and
bounded chunks. Collection entries with descriptors are stored as records, each whole in
one chunk. A whole Map or Set written or received with up to eight entries uses a
compact scan. A larger one uses a hash lookup with entry ordinals. During partial
edits a collection stays hashed until its count falls to four. Each node builds
its own lookup from the entries it receives. [Arena layout and transfer](arena-protocol.md#stored-structures-and-root-transfer)

<!-- DIAGRAM:memory -->

### Text is compact, with explicit sharing

- **UTF-8 by default.** UTF-16 is a database-creation option. Both preserve valid
  Unicode; malformed input is rejected before commit.
- **Plain by default.** Fields explicitly marked Dictionary share equal original text
  through one dictionary per database. There is no automatic policy switching.
- **Stable text references.** A secondary index copies each text part of 64 bytes or less and
  shares the text entry of a longer one instead of copying it. An entry has one count of
  the blocks that refer to it; it is freed when the last of them is freed, after the
  readers that could reach it have left.
- **Schema-owned comparison.** Ordinal is the default; individual fields may use
  OrdinalIgnoreCase. Case-insensitive lookup still preserves the original spelling.

### Space is reused throughout the database lifetime

Size-class free lists find reusable slots without scanning all segments. A background
turn on a master or child can move one block under the writes lock. A region below half
live occupancy can supply a block to an earlier segment. A nearly empty segment can
also supply a 32 KiB or 64 KiB block to existing space in another active segment.
The publishing edge changes atomically. Earlier readers retain the old block through
their epochs. A stable identifier keeps every stored reference to shared text valid
when that text moves. Primary lookups and secondary index searches keep their results.
Empty segments enter a limited reserve or return to the native allocator. Collection
shrink returns sustained excess lookup capacity using a separate writer-owned reserve.

Initial segment sizes, chunk sizes and work budgets are specified in the engine
contract. They are starting settings to measure, not unresolved architecture choices.
The PostgreSQL **256-byte saved unit is separate from native allocation sizes**.

<a id="reads-ownership-and-concurrency"></a>
<a id="queries-and-indexes"></a>

## Reads and indexes

**Ordinary reads return owned copies.** Later updates cannot change a value already
returned to application code. Both sets offer a short synchronous
[protected view](arena-protocol.md#protected-views) of one entity in the arena. The
set by name uses schema fields. The optional build-time generator supplies typed
properties for a class set. Both views keep the same stamped state while a write
publishes. The compiler keeps borrowed values and read-only byte parts inside the
callback. The caller keeps the callback short and avoids waiting, I/O and database
calls. A viewer can delay reclamation, which can delay writes and child application
under memory pressure, closing and entry when every protection slot is occupied.

A read is protected by an epoch and takes no lock: what a write replaces or removes is
freed only after every read that could reach it has left. A read is coherent for one
entity. Several reads, an enumeration or a graph walk do not create a shared snapshot.

The master keeps a queue per [advisory lock name](../decisions/advisory-locks.md).
An ordinal hash selects one of 32 gates on the master. Names that share a
gate still have separate queues. Consecutive shared requests can enter together.
An exclusive request waits for every holder ahead of it. Ordinary reads and
writes need no lock handle. When a local retry stops waiting for a write that
can still publish, the master records that pending outcome. A release keeps
incompatible requests waiting for the outcomes recorded by then, even if the
caller's disposal deadline passes.

Each connection uses the master's existing queues for local and remote callers.
Each grant captures the published position. The child checks the grant's
history, waits for local application and checks that the original connection
still owns it. A [forwarded write](write-path.md#forwarded-writes) can outlive
its input and its connection. Its outcome can therefore delay handoff.
Lock frames travel on the replication connection. Cancellation and release
identify one acquisition on that connection. A child that loses the link
invalidates its handles. A new child must acquire afresh.

| Access path | Selected mechanism |
| --- | --- |
| Primary key | A hash table of the engine's own, read without locks while a write is published → stable root control entry |
| Declared secondary index | A B+tree of the engine's own whose published nodes never change: a write copies the node it changes and publishes the copy by one store, a reader takes no lock ([index structures](../decisions/index-structures.md), [how it works](ordered-index.md)); single or composite keys; built and kept on every node; walked in index order or its exact reverse, one step at a time with no read protection held between steps |
| Application-defined traversal | Explicit, budgeted .NET enumeration |

The caller names the index. A key gives a value to each of as many leading fields as
the index has, one of them can have a set of values, any of which matches, and a range or
[the beginning of a text](ordered-index.md#the-beginning-of-a-text) can follow on the next field.
A search can carry conditions on further indexes; it walks the index it
is called on and [checks the conditions](ordered-index.md#conditions-on-several-indexes) on the state
it returns, before it copies the entity. Master and child support Limit and
Offset in either direction. A walk returns each entity at most once and remembers
what it returned within the read limits. The matches can be [counted](ordered-index.md#a-count)
without a copy. The entity that has a value in a unique index is
read by it [as by its primary key](ordered-index.md#the-read-by-the-full-key-of-a-unique-index),
as a copy or in a view, and is found also while a batch moves the value. A
named-index lookup never silently becomes a full scan. A value of a key or a bound is
bound once to the type of its field by the allowlist of
[Q07.3.6](../decisions/queries.md): the same number given in another type is accepted,
nothing is rounded, no floating-point or Decimal value binds to an integer field, a
Decimal never binds to a floating-point field or the reverse, and an Enum value has to be one its enum type allows. Every node builds its indexes locally
before readiness and maintains them with entity changes. An index can go through one List, Set or Map, and
then finds an entity [by each of its members](ordered-index.md#an-index-over-the-members-of-a-collection).
Automatic index choice and keyset continuation are not in this milestone.

**Unique is explicit.** The master validates the final state before effects commit.
A conflict rejects the whole operation or WriteBatch. Keys with any null component
are exempt. A write of a value that another write, prepared and not published yet, takes
or gives up waits for that write and is decided again. A child checks its unique indexes
once, at the position it becomes ready at, and after that every transaction it receives,
on the state the transaction leaves. A
batch may swap unique values or delete and reclaim one atomically. A batch is executed by the
master, also one a child forwards to it as one request.

<a id="writes-and-persistence"></a>

## Writes and durability

Applications submit complete owned copies with `Insert`, `Replace` or `Upsert`.
`Insert` requires an absent key, `Replace` an existing one, and `Upsert` accepts both.
An explicit partial update assigns fields and edits collections of one existing entity.
When a command changes the entity, the engine publishes a fresh root and shares
unchanged value blocks with the previous version. An unchanged update keeps the root
and revision and publishes a position. A version declared on the entity type makes a
replace, and a delete given the entity, fail on a stale copy; an expected revision does the
same for a partial update. A successful update reports each command's outcome in its original order.

A master refuses a write before publication if it cannot reserve the required memory
or address a usable root slot. The exception reports `WriteRejected` with `Memory` or
`RootSlots`, respectively. A single delete takes a reserve the master keeps for it, bytes
in its headroom and blocks of the size of its index nodes, when nothing else is left. With an index over the
members of a collection that reserve grows with the most members one entity has. A resource failure of a batch has no operation index.

After open the master ends a provider attempt that makes no progress for
`PersistenceAttemptTimeout` (five seconds by default); a large commit or save of the base
that the store keeps taking may last longer in all. It then goes on without a call that does not
return, and keeps what a commit or a save was lent until it does. An open and the release of the
leadership have `OpenTimeout` each and are bounded in the same way. A confirmed rollback
gives `Unavailable` and leaves the master Ready. After a lost connection or an
uncertain commit the master takes its leadership back and settles the group by
its operation IDs, while the writes wait and reads go on, within
`PersistenceRecoveryTimeout` (30 seconds by default) from the end of the attempt that failed; a
large group sent again within it may last longer while the store keeps taking it.
When that wait passes, or another master has taken the store, writes that may
have committed report `IndeterminateOutcome`, the others `Unavailable`, and the
master faults. If the store answered in that time and does not confirm, as while a
synchronous standby is away, the writes end in the same way and the master stays
Ready: it serves reads, reports `StoreNotConfirming` and goes on by itself once the
store confirms. It faults when the store then gives no answer for that long. Once the
store confirms, the master first settles the writes that may have committed: one that is in the
store is published, one that is not is dropped, and none is sent again. New writes
meanwhile wait up to `PersistenceRecoveryTimeout` and one attempt, and then report `Unavailable`. The
receipt lookup of a retry waits for the store in the same way.
A store that lost a commit the master acknowledged, or only a checkpoint, as after
a failover to an asynchronous standby, faults the master at its next write or
leadership check.
Reopen the same store and look up each operation ID. A journal size limit is
planned.

<!-- DIAGRAM:write -->

### A WriteBatch is one transaction

A batch may change different entity types in the same database. It contains
at most one operation per type/key. Resources bound the size of a batch or entity.
Each addition reserves local capacity for its input snapshot and the structures that
own it. An addition that exceeds that capacity leaves the batch as it was.
Disposing an unsubmitted batch discards its snapshots and keys and returns
the reservation immediately. Submission transfers ownership to execution.
Disposal then has no effect, even while the call is pending.

Execution separately reserves the capacity it needs. Validation, durable effects and publication preserve the all-or-nothing
boundary for a batch of complete writes, deletes or partial updates. Children preserve
that boundary during replay.

It is a transaction of the database, not one the application works inside: a batch
cannot read, and there is no interactive read/write transaction.

Readers continue during storage I/O. While the batch
is published, only a read that meets one of its entities waits, until its position is
published, and a read that begins at that position sees all of it. A search or an
enumeration that runs across the publication is no snapshot: it may return some entities of
the batch as they were before and others as after
([write path](write-path.md#a-write-batch)). The master can send
independent writes to PostgreSQL in one transaction. Each keeps its
own outcome and each success takes its own position. Only an explicit
batch gives the caller atomicity across multiple changes.

### The saved base and journal replay

Each successful write appends one logical journal entry, including a
no-op or a whole batch. A background checkpoint inside the master
copies the images of the roots changed since its last position from
the arena into the saved base, in bounded transactions, and then moves
the position. It starts on journal bytes or on age, and a graceful close
saves what the base is still missing. Recovery reads the base on a task of
its own while it places it in runs, replays the journal after its
position, skipping what the base already holds, and builds the indexes
once. Journal partitions wholly
behind the position are dropped, and the receipts of expired admission generations
are removed as the master's own work
([expiry, cleanup and crash ordering](operation-retry-protocol.md#expiry-cleanup-and-crash-ordering)).
The base holds images, never arena addresses, so compaction of the
arena does not touch it ([checkpoint and loading](checkpoint-and-load.md)).

If committed publication fails, the instance stops serving data until reopen/recovery.

**Write retries.** A write has an automatic operation ID,
including a delete of an absent key. One batch has one ID. After a lost
reply use the ID on a connected node to ask the master for the outcome.
Lookup alone cannot confirm local application. On an explicit repeat,
submit the original request with that ID. A new ordinary call has its
own ID even when its arguments match. The [master retains the outcome](operation-retry-protocol.md#memoryonly)
for **15 minutes by default**. Closing a MemoryOnly master ends that
history. Durable receipts keep their promised expiry through a restart.
A `SynchronizationTimeout` with `CommittedPosition` already
proves commit. Wait for the position before a dependent read.

## Replica lifecycle

Initial loading and live updates come from master memory over the internal connection.
The master listens at every address of its machine that the host of its `ListenUri` stands
for, or its open fails. It ends a connection that has not introduced itself within a third
of its `SlowPeerTimeout`.
Its handshake checks that both nodes speak the same formats and serve the same
`DatabaseName`: a master answers a child of another name with its reply alone, and the
child's open fails at once with `InvalidConfiguration`, both names in the message.
Children that start together load in parallel, at most `ConcurrentChildLoadLimit` at once,
10 by default. A child beyond it waits for a turn, in the order it came, holding only the
buffers of its handshake; each turn that frees for another tells it to wait on, and the
`OpenTimeout` of both nodes counts again from there. At its turn the master reserves the
memory of the load and, when the budget cannot hold it, waits for memory to be released
within the same `OpenTimeout`.
A new child receives the whole database, builds local indexes and catches up through a
fixed published position before opening reads. That may take as long as it needs while the
application writes: until the child is ready, the master bounds what it keeps for it by bytes
alone, and the child itself by its signs of life. The stream carries the effective fields
and collection edits of a partial update and identifies the root version they extend.
Capture and complete writes send whole roots. If the child cannot hold the initial
state, opening fails with `Unavailable`. A ready child with insufficient capacity
keeps its applied position and local reads. It retains the blocked frame or assembled
transaction and retries in order on the same connection when useful capacity returns.
Only a fully applied transaction advances its applied position. If the shortage
persists, the master can disconnect the child. The child keeps its last applied
state for local reads.

A child that loses its master connects again by itself, at once and then with growing
pauses, and never gives up while it is open. It names the position it has applied. The master
holds what the child lacks for up to `SlowPeerTimeout` and within the same byte limit as for
a connected child, so a short interruption needs no load. When the
master no longer holds it, or the child holds a state the master does not have, the child
loads the whole database again, in the same instance: the objects an application holds stay
usable. It serves its old data until the new load begins to arrive, then frees it and holds one
arena at any time. Reads wait meanwhile until the reload has taken `ReloadReadTimeout`, and then fail
until it is over. A child with too
little memory for the database stops after a second attempt and is `Faulted` with the reason
`Memory`. See [coming back](milestone-1-engine-contract.md#coming-back) and
[loading again](milestone-1-engine-contract.md#loading-again).

Once a child is open, and a master already from the end of the data a child loads,
each node waits up to its own `PeerSilenceTimeout` for
the next byte from the other. The default is 30 seconds on a master and
20 seconds on a child. A node with nothing to send gives a heartbeat after a
third of the time the other waits. A heartbeat says nothing about freshness
and needs no acknowledgement. A child that
reads no byte for that time reports `Disconnected` with `MasterTimeout`.
A master ends the connection of a child it read no byte from, and the
[advisory locks](../decisions/advisory-locks.md) of that child end as on any
loss. Bytes that wait for a busy receiver count as arrived. The
[receive deadline](milestone-1-engine-contract.md#following-the-master)
excludes time spent applying changes or waiting for local space.

<!-- DIAGRAM:replication -->

### A position carries the dependency between requests

A child gives a [forwarded write](milestone-1-engine-contract.md#a-write-through-a-child)
one `SlowPeerTimeout` from queuing through a validated answer, 30 seconds
by default. Expiry removes a queued write or ends the connection if the
sender has taken it. Possible delivery without a definitive answer gives
`IndeterminateOutcome`. With proof the write could not run, the child
reports `Unavailable`. Every send of a Ready child, an acknowledgement on
its own included, has the same `SlowPeerTimeout`, started again by each part
the socket takes; when it passes, the child reports `Disconnected` with
`ConnectionLost` and keeps serving its reads.

After a confirmed commit the child waits separately for local application.
The next request carries that position, which includes its history and the leadership that
wrote it, to any child and waits
there once for at least that position with `WaitForPositionAsync`, with a timeout; then it
reads and writes as usual. No read or write takes a position. If the
child does not apply a committed write in time, or closes or faults
before it has, `SynchronizationTimeout` carries the committed position.
The message explains how the wait ended. Never submit the write again.

If the store fails over and loses commits, the next master writes other data under their
sequences. A wait for the position of a lost commit fails with `HistoryMismatch`, or on a
child that does not know its leadership with `SynchronizationTimeout`; it never succeeds on the
other data. A loss of the master does not end a wait: it succeeds when the child is back in
time. The [decision](../decisions/session-consistency.md#a-position-names-its-leadership)
has the rule.

<!-- DIAGRAM:session -->

Waiting does not freeze the database or chase a moving latest position. A later update
may already be visible. Unconstrained reads can use intact local state during lag or
disconnection. On either role, `GetLocalStatus()` reports the local position
while Ready. A child can report connection loss or pressure without knowing
how far behind it is. This observation gives no guarantee for a later read.

The master keeps one shared history until the remaining children confirm
application. For each child, including one loading, `PendingDeliveryByteLimit`
bounds the encoded bytes beyond its one largest unconfirmed transaction.
`SlowPeerTimeout` limits the age of the oldest such transaction, a stalled
send and the time all connections get to finish together when the master closes or faults.
The age counts from the moment a loading child is ready, and the time in which
the master does not read a child is left out of it.
A child that crosses a bound loses its claim, connected or not. See
[delivery and release](milestone-1-engine-contract.md#the-tail-of-the-children).
An empty restarted child cannot serve data offline.

<a id="deployment"></a>
<a id="control-and-maintenance"></a>

## Operations and milestone scope

The environment supplies one master and its URL. Lattice does not elect a replacement
or promote a child. A PostgreSQL store occupies one dedicated schema.
Multiple stores in the same physical database have independent catalogs
and leadership. Initialization creates the schema, catalog, leadership record,
control row, receipt table and journal atomically. A direct session holds an advisory lock
for that store. While held, another master is refused. Each acquisition
advances a store-local leadership number, half of it random. Each transaction that changes the
store checks this number. The master checks its session every `LeadershipCheckInterval` (five seconds by default). A master whose
session ended takes the store back while the number is still its own and waits for a store that does not
confirm; otherwise it faults and has to be reopened. A faulted master closes its session as soon as the turn of the store and the checkpoint in progress
end, so that a replacement can open the store at once. Beside that, a master that faults ends the connections of its
children as a close does, so that each hears of it and looks for the next master. MemoryOnly
masters each own an independent database.
The replication port is
protected by the deployment, not by the engine: it must be reachable only from the
nodes of the database. The database name keeps a child from loading another database
through a wrong address; it authenticates nobody. An application pod can embed a
child; its open has a finite, configurable timeout. The engine reports ready only
when its database state and indexes are complete; how a pod's probes use that is a
hosting decision.

- **Diagnostics.** [Local status](storage-and-maintenance.md#status-observations-and-failures)
  stays available through close. DI services, HTTP endpoints and forwarding a
  master status request through a child are planned.
- **Backup and restore:** infrastructure uses PostgreSQL mechanisms. Restore into a
  separate target, verify it, then activate a new history; children reload fully.
- **Automatic maintenance:** MemoryOnly master and child run bounded compaction,
  epoch reclamation and collection shrink. A Durable master also saves its base in the
  background and drops the journal partitions the base covers.
- **Planned:** a master that keeps the application's own PostgreSQL tables in memory
  ([proposal](questions/application-tables.md)).
- **Deferred:** OQL, joins, taking part in external transactions, cross-call graph snapshots, lazy
  schema conversion, manual maintenance commands and a management UI.
- **Not part of the design:** a partition layer, and election or promotion of a master.
  These were removed, not postponed.

Declared indexes, Unique indexes, collections, PostgreSQL durability and atomic
multi-type WriteBatch remain first-milestone requirements. Consumer integrations adapt
to these contracts. The first is the storage for ASP.NET Core Identity,
`Moltaro.Lattice.AspNet.Identity`: each kind of Identity data is an entity type of the
application's schema, every lookup is a key or a declared index, a user or a role is saved
in one batch with what was changed for it, and the master keeps names unique and refuses a
stale copy. The [Identity guide](../guide/identity.md) says how an application uses it, and
[the stores of ASP.NET Core Identity](identity-stores.md) how they are designed and why.

## Release targets

The first reference dataset has **121,000 roots** and a deployment profile of **5–10
children**. These are acceptance targets, not measured production results.

| Scenario | Required target |
| --- | --- |
| Ordinary offered load | 10,000 local reads/s per child; 200 changes/s total through the master |
| Small-operation p99 | Local read ≤1 ms after synchronization; child-facing write ≤50 ms |
| New child ready | ≤10 seconds on the reference dataset under ordinary load |
| Retained storage memory | At least 25% below the equivalent optimized managed reference |
| Ordinary/startup node peak | ≤1.5× the defined steady-state node memory |
| Separate burst | 10,000 changes/s for 30 seconds; recovery within 60 seconds at ordinary load |

Implementation, integrated fault/concurrency checks and full-system measurements remain.
The physical baseline is specified; prototype measurements establish individual mechanisms,
not a completed production engine.

## Supporting documents

Follow the document that answers the question, rather than searching through this overview.

- [Engine implementation contract](milestone-1-engine-contract.md) — exact layouts,
  ownership, protocols, starting limits and required verification.
- [Accepted decisions](../decisions/README.md) — guarantees, rationale and alternatives.
- [Performance and evidence](performance-requirements.md) — target definitions;
  [prototype evidence](prototype-evidence.md) retains the historical measurements.
- [Planning handoff](planning-handoff.md) — scope and inputs for milestone/sprint planning.

Historical comparisons remain in the Markdown evidence and decision records. This page
shows the selected first-milestone architecture.
