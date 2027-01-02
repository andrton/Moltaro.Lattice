# Where the contract stands today

The state after the last closed sprint; the coordinator keeps it current.

**In the contract and working.** Opening and closing; master and child;
MemoryOnly and Durable with PostgreSQL. The compiled schema: the closed JSON descriptor with identities of entity
types, fields, indexes, enum types and owned types, scalar fields, enum and Flags types,
text policies and the string encoding, owned values, Lists, Maps, Sets and references,
index parts that are paths into owned values and through one List, Map or Set; binary save and load with a digest; both
fingerprints; the optional .NET class, bound by one table for every position, with a .NET
enum that has to agree with its enum type. Records and owned values that hold nested
values and copy what is set into them. Sets by class and by name support reading,
enumeration, insertion, replacement, upsert, deletion and expected revisions for scalar
and Enum fields, owned values, Lists, Maps, Sets and references. All declared key types,
both text comparisons, both encodings, and Plain and Dictionary text storage are supported.
Both sets search declared secondary indexes on a master or child. `IndexKey.Equal`
matches up to four leading fields and `ThenEqual` each field after them, one field can have
a set of values (`In`, `ThenIn`), and a range can follow on the next field (S25Q, part 2).
`Get`, `TryGet` and `TryView` of a unique index read the one entity that has a value, as by
its primary key, also while a batch moves the value (S25Q, part 3). A search can take
conditions on other indexes of its entity type and copies only what meets them all (S25Q, part 4).
An index over the members of a collection finds an entity by each of them, once (S43, part 1).
A key can ask for the texts that begin with a given one, and `Count` gives the number of matches
without a copy (S43, part 2).
Searches support both directions and pages with Offset and Limit (S15, part 1).
A write batch can span entity types (S17). Partial updates assign fields and edit
Lists, Maps and Sets, alone or in a batch (S20). A write through a child succeeds
once that child has applied it. Every read answers at once from what the node has; an
application carries the position of its last write and waits for it once with
`WaitForPositionAsync`, which has a timeout. No call takes a session (S33F, part 5).

Both sets offer protected views, by name or through generated typed properties
(S21–S22). The application reads one entity in place in a short synchronous callback.
`ReadMemoryLimit` and `ReadTimeLimit` bound enumeration and index searches when set.
The instance's `MemoryLimit` covers storage, write preparation, publication and
active connections (S24). A write that cannot fit reports `WriteRejected` with
`Memory` or `RootSlots` as the limit. The master accounts for retained delivery
history separately (S25N).

**How the engine does it.** Since S12 `LatticeDatabase` lives in the engine assembly and
opens the engine; the placeholder is deleted. Mechanisms of `Moltaro.Lattice.Engine`: the
arena of native memory — segments, size classes, regions, the block header, relative
addresses, the reserve, the memory limit and its counters — and the table of root entries
with generations (S04); the root layout compiled from an entity type of scalar fields,
with the writer and the reader of a root — fixed fields at their declared width, String
and Binary values inline, in a block of their own or in chunks (S05). The measurement
program `Moltaro.Lattice.Measurements` holds the reference fixture, its first scenario
and the development manifest (S05). The first engine database was a MemoryOnly master that
inserts, reads, replaces, upserts and deletes entities of scalar fields by primary key,
by class and by name, with revisions, positions and sessions; layouts compiled at open;
the lookup claim and the protection of a root, with no code of the application inside
a gate; reads that allocate the returned copy and nothing else. The scenario tests of
reads and writes run on it (S06; through `LatticeDatabase` since S12). The instance budget applies to
engine-owned pending work. The core refuses malformed text. From S07 the engine
stores every key type of the catalog — the eight integers, String with either
comparison, Guid —, a String field compared without case, Enum fields and a schema in
UTF-16, through one comparison and hash service of the schema; the validation of the
core checks enum values, and a write batch takes one operation per entity as the schema
compares keys. Text compared without case is compared by a case table of Lattice's own
in the core, the simple uppercase mapping of Unicode 16.0.0 in version 1 of the table,
and not by the runtime: keys, Map keys, Set members and the identity of a batch read it
through one rule. From S08, part 1, a read of the engine is protected by an epoch and
takes no lock; what a write replaces or removes is retired and freed once the reads that
could reach it have left; the primary index is a hash table of the engine's own that is
read while a write is published; the package `Arc.Collections`, referenced by the engine
and used by none of its code, was removed in S13 by the owner's decision of 18 November
2026, and the secondary indexes of S14 are a structure of its own. Since S13 a String field
with Dictionary storage is stored once for the database: a text entry of the arena that
holds the exact bytes, the root holding its relative address, one count of the blocks
that refer to it changed only under the lock of the writes, and a table by content that
only writes use; a read of such a field costs what a read of a Plain value out of line
costs, and a child builds its own entries from the bytes it receives. From S08, part 2,
an enumeration of the engine goes on while entities change and the index grows: it
remembers the keys it has returned, returns no identity twice and every entity nobody
changed, and holds nothing between two steps; the options `ReadMemoryLimit` and
`ReadTimeLimit`, none set by default, bound the memory and the time of a pass, and no
call carries limits of its own; every hash of the primary index uses a seed the instance
draws when it opens. Since S09, part 2 a write of the engine is prepared and published
under one lock of the writes, one write at a time, and handed to a storage step in
groups of at most 32 writes or 8 MiB; in MemoryOnly that step completes at once and the
call publishes in the same hold. The master orders conflicting writes at admission.
Calls still waiting for room have no FIFO guarantee. A token can withdraw a write until dispatch. A publication failure leaves the
instance `Faulted`. Later close calls join the same operation. Since S33F, part 5 every read is
synchronous and takes no token; a key is given by name without a box. From S10 a master of the engine listens on its `ListenUri` and a child of the engine
connects over TCP, loads the schema and every entity with its revision, and becomes Ready;
a frame carries a CRC32C and no address travels; `OpenTimeout` bounds reaching the master
and the time without a byte. From S11 the master keeps writing while children
load and follow: a child ends its load at a fixed position of the master and applies the
master's changes in order, each whole, at the master's positions and revisions; the
master releases a change when every participating child has confirmed application.
Since [S25N](sprints/s25n.md) the master disconnects children that exceed
the byte or time allowance. From S12 a child forwards its writes to its
master on its one connection: the child validates and encodes the root, the master checks
it as a child checks a root of a load and executes it, and the reply reaches the child
before the transaction of that write; the call returns when the child has applied it.
Since [S25T](sprints/s25t.md), the child's `SlowPeerTimeout` bounds the
time from queuing through the master's validated reply. Expiry before take
removes the queued call. After take it ends the link. A timely `Closed` frame
proves an unanswered write did not execute. If delivery was possible and the
outcome remains unknown, the child reports `IndeterminateOutcome`.
A confirmed commit has a separate synchronization wait.
Since [S33](sprints/s33.md) a master loads at most `ConcurrentChildLoadLimit` children at
once, 10 by default; the others wait for a turn within their `OpenTimeout`. A forwarded
write waits on the master for memory at most half of the time its call had left, then ends
`Unavailable`, not executed. A child keeps a reserve for one forwarded delete of one frame.
Every send of a Ready child is bounded by `SlowPeerTimeout`.
Since [S33S](sprints/s33s.md) the reply of a forwarded write counts against the memory budget of
the master until it is sent. A master that has no memory for a reply reads nothing more from that
child until the child has taken it, and disconnects a child that keeps its sends waiting for
`SlowPeerTimeout` in all during such pauses.
Since [S33H](sprints/s33h.md) every instance sets `DatabaseName`, the same on the master and
its children, and both send it in the handshake. A master answers a
child of another name with its HelloReply alone, and the child's open fails at once with
`InvalidConfiguration`, the address and both names in the message.
Since [S34B](sprints/s34b.md) a child's receive deadline counts only while it waits for bytes:
every byte starts `PeerSilenceTimeout` again, or `OpenTimeout` in a load and its catch-up, so a
master that keeps sending, however slowly, is never lost. An operation ID is admitted while its
generation is open or until the retention that generation began with has passed since its start,
and an admitted write never expires before its outcome; a Durable master gives the ID of a write
made on it once the write has its slot.
Since [S34L](sprints/s34l.md) a master looks up the host name of its `ListenUri` while its open
waits, within `OpenTimeout`, and listens at every address of its machine that the name resolves
to, all at one port, or its open fails; `ListenUri` reports the host as given. A connection has a
third of the master's `SlowPeerTimeout` to send its Hello.
Since [S34](sprints/s34.md), part 1, a master notices a silent child as a child notices its
master: `PeerSilenceTimeout`, by default 30 seconds on a master and 20 on a child, is each node's
own wait for the next byte of the other, and each asks the other in the handshake for a heartbeat after a third of it
without a send (protocol version 6). A child that is silent for longer is lost: its connection is
reset, its waiting lock requests go, and its locks go to the next callers once the writes the
master accepted from it have settled.
Since part 2 a position and a revision name the leadership they were written under (protocol
version 7). A wait for the position of a write that a failover lost fails with `HistoryMismatch`,
and a conditional write that expects a state of that write conflicts. A master whose store lost
anything it saw confirmed, a commit or a transaction of the base, becomes Faulted, and the next
open goes on with what the store holds.
Since part 4A a child that lost its master connects again by itself (protocol version 8). Meanwhile
it serves reads at its position and refuses writes, and a wait for a position goes on until its own
deadline. It goes on from its position while the master holds what it lacks. Otherwise it loads the
database again by itself, in the same instance, from part 4B on: reads wait until that has taken
`ReloadReadTimeout` and then fail until it is over, and a master of another schema is refused and named
by `SchemaChanged` while the child keeps its data. A child whose loads fail for a cause of their own goes on
trying and says `ReloadFailed`; the error of a read has that cause as its inner exception.
From part 4C on a load may take as long as it needs while the application writes: until the child is Ready,
`PendingDeliveryByteLimit` and the child's silence bound it; `SlowPeerTimeout` bounds only a send that stands still while the data
is sent. Since [S34D](sprints/s34d.md), a success is only what PostgreSQL has confirmed under its own settings, a synchronous
standby that it requires among them. A master takes its store back over a new connection, and opens one, only once the server has
confirmed a commit that changes nothing: a server in recovery refuses it, and an old primary beside the promoted one cannot confirm it
while it requires a standby and has none. While no such standby confirms, writes end with `IndeterminateOutcome` or
`Unavailable`, and no master opens the store. The running master stays Ready and serves reads with the reason `StoreNotConfirming`,
settles what is in doubt once the store confirms, and goes on by itself. One whose store is silent becomes Faulted
`PersistenceRecoveryTimeout` after the first attempt without an answer: by default 35 to 45 seconds after the last answer.
Since [S34E](sprints/s34e.md) that holds whatever the driver does: the engine gives up a call that does not return, a commit, a
save of the base, an open or a close among them, and keeps what a commit or a save was lent until the driver returns. From S14 every declared secondary
index is a copy-on-write B+tree of the engine's own in the arena: its published nodes
never change and a reader takes no lock; the entries of a write are installed in the hold
that publishes its root, the upkeep of every index of a type in one place
(`ChangePublisher`); a search by the full key returns an entity only if its current state
has the key. A text key of 64 bytes or less is copied into the entry whatever the storage
mode of its field, a longer one references the text entry of its root, and a field that
is part of an index stores a value longer than 64 bytes as a text entry. A child builds
its indexes while it loads and keeps them while it follows. A search remembers the
entities it returned or passed over, so an entity is returned at most once, also across a
delete and a re-creation and when its key moves ahead of the walk. From S16 a unique
index gives a value one owner: the master refuses a write that would give it a second one,
with `UniqueConstraintViolation` and the name of the index, and a write whose value another
prepared write takes or frees waits for that write; a key with a null part is exempt; a
child checks its unique indexes at the position it becomes ready at and stops on a
violation it would have to apply. From S17 a write batch is one write at one position: its
changes are reserved and checked together on the state they leave, its members are stored
before the position is published, so no read sees a member in its new state before every
member is visible, and a child applies it through the same publisher and acknowledges only
its position; a batch committed through a child reaches the master as one request. Since
S18, owned values and Lists live in the root's storage tree and references are keys. S19
adds compact Map and Set storage through eight entries and a local hash lookup above eight.
Placement checks collection uniqueness under the declaration, as does a child skipping a
received state during catch-up. Wire format 9 carries the entries, partial update
commands, their effects and command outcomes. The receiving node builds its own
lookup. The layout version stays at 2.
Whole-entity operations support the collections through either API.

**Durable writes and recovery.** A master defaults to Durable. Set
`LatticeDatabaseOptions.PersistenceProvider` to an implementation of
`ILatticePersistenceProvider`. The separate PostgreSQL package supplies
`LatticePostgreSqlProvider`. Each store has its own PostgreSQL schema,
catalog, history and exclusive master session. Multiple stores can
share one physical database. The catalog, version 2, keeps the
`DatabaseName` the store was created with; an open under another name
fails with `InvalidConfiguration`. `ILatticePersistenceProvider.OpenAsync`
takes the engine's check of the stored catalog and calls it before it
advances the leadership number, so an open refused for the name, the
schema or damage leaves the store as it was. Children use MemoryOnly and load from
the master.

Direct and forwarded calls use the same [write path](../../design/write-path.md#postgresql-admission-and-commit).
Up to 32 operations are active. Callers waiting for room still hold
their inputs. One transaction per group checks leadership and commits
admissions, outcomes, journal changes and positions before
publication. A semantic refusal retains
its result without advancing the position.
Since [S33S](sprints/s33s.md) an attempt ends once `PersistenceAttemptTimeout` passes without
progress, which a provider reports through the `reportProgress` argument of `CommitAsync` and
`SaveBaseAsync`, so a large group on a slow store goes on while it moves. A caller's cancellation
never reaches a call to the store. Resolve uncertain outcomes
with the same operation ID under the [retry rules](../../design/operation-retry-protocol.md).
A faulted instance requires reopening.

The master loads its catalog and its saved base, then replays the
journal after the position of the base before listening. Consume each
borrowed `ReadJournalAsync` entry and `ReadBaseAsync` image before
advancing the enumerator. Reopen rebuilds data and indexes, verifies
the recovered position and root counter, and preserves history. A
background checkpoint saves changed roots into the base after
`CheckpointJournalBytes` of journal or `CheckpointAge`, and the
PostgreSQL provider drops the journal partitions behind it. As its own work,
apart from its check of the leadership, the master rotates the admission
generation when it is due and retires the generations that have expired: it
marks them retired in the admission state, then removes their receipts in
bounded calls of
`RemoveReceiptsAsync`, which a provider implements by the generation an ID
carries in `LatticeOperationId.Generation`.

`database.Locks` grants [named advisory locks](../../guide/advisory-locks.md)
to cooperating callers on the master and its children. A child waits for the
grant position locally. Ownership ends with the original connection.
Ordinary reads and writes do not consult the lock table.

**Planned work**

| Feature | Sprint |
| --- | --- |
| The application's own tables as the source | S44, S45 |
| Activation of a restored database | S36, Epic 3 |
| Schema migration | S37, Epic 3 |
| Diagnostics | S39, Epic 3 |
