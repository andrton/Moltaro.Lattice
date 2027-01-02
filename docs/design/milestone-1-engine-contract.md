# Milestone 1 engine implementation contract

Technical baseline and planning handoff, 14 November 2026. The mechanism
baseline is fixed here under the instruction to finish first-milestone design,
including the subsequently accepted consumer-required unique secondary indexes.
This is a specification for implementation, **not a milestone/sprint plan or a claim
that the production engine is implemented or verified**. Planning belongs to the
receiving agent. Product semantics remain owned by the linked decision records.

For milestone 1, this document and [operation retry protocol](operation-retry-protocol.md)
resolve earlier notes saying that physical mechanisms, framing or numerical starting
settings still need selection. Historical alternatives and experiment limitations
remain evidence; they are not another approval queue. Internal tuning values below
may change on evidence without changing observable guarantees or persisted formats.

## Delivery boundary

One database per engine instance, an embedded or hosted authoritative master, a
PostgreSQL Durable provider and MemoryOnly child replicas. Implement the complete
write/recovery/replication path. The first workload is users, groups, roles and
settings with 5–10 children. Include the accepted schema/type model, owned trees,
key references, typed and schema-driven access, protected read-only views, explicit
partial updates, atomic multi-type WriteBatch and declared-index access.

OQL, joins, cross-call snapshots, external transactions, partitioning, automatic
failover, lazy mixed-layout migration, manual maintenance APIs and administration
UI are outside this milestone. The broad v1 query-language decisions remain future
scope. Do not remove indexes, persistence, compaction or replica/session consistency
to make the first milestone look smaller.

The [performance requirements](performance-requirements.md) own release targets:
121,000 reference roots; 10,000 local reads/s per child; 200 logical changes/s total;
ordinary p99 local read <=1 ms and child write <=50 ms; one-child startup <=10 s;
retained storage reported per entity by component, with no growth between builds left
unexplained and its ratio to the optimized managed reference reported without a
threshold; ordinary/startup node
peak <=1.5 times steady memory. The separate burst is 10,000 changes/s for 30 seconds
with recovery within 60 seconds at ordinary load. These remain unproven product gates.

## Component boundaries

| Owner | Responsibility and dependencies |
| --- | --- |
| Schema/catalog | Compile JSON/builder input into immutable field/layout/index metadata; no transport or persistence dependency |
| Arena | Native segments, owned blocks, string storage, root entries and lifetime protection; depends on compiled schema |
| Index owner | The primary hash table and the copy-on-write B+trees of the secondary indexes, both the engine's own, comparison, capacity and node reservations; depends on the arena and its text entries |
| Mutation coordinator | Admission, per-root ordering, preparation, ordered commit/publication and results; owns reservations, never application callbacks inside publication |
| Durable storage | The engine's part of durability: the encoded format, the journal and its receipts, the checkpoint of the arena into the base, the order of recovery, the policy of cleanup and retirement. It reaches a store only through the public provider contract |
| Storage provider | The storage operations of the public provider contract, each with the guarantee the contract states, among them the leadership of a store, journal transactions with their receipts and positions, the saved base with its position, the streamed base, cleanup. It stores versioned encoded effects and root images, never native pointers, and passes the conformance tests of the contract. Only PostgreSQL is due in this milestone. SQL Server follows later ([Q09.6](../decisions/persistence-backends.md#a-public-provider-contract-and-a-second-provider)) |
| Replication session | Binary framing, initial capture and ordered application; consumes the same prepared-effect application path; no SQL dependency on children |
| Facade/bindings | Typed copies, generated/protected views, dynamic schema access, explicit indexes and position waits; delegates all mutations to coordinator |
| Diagnostics | Read engine counters/state; host mounts DI/HTTP services; child may forward master status over the internal connection |

The public facade in this repository already contains API and managed in-memory behavior.
Treat that as an integration surface, not proof of the native/Durable/distributed
engine. Preserve its established naming and position concepts; reconcile missing
capabilities explicitly rather than implementing two competing public APIs.

## Native layout and allocation

Use ordinary native allocations, initially 4 MiB segments, aligned to 16 bytes.
Do not mmap a mutable SQL image. Segment IDs are UInt32 table slots; offsets are
UInt32 byte offsets, packed into a UInt64 relative address. Address zero is null.
Native addresses never appear in durable records or public API results.

Active segments belong to this database only. Initial size classes are 16-byte steps
through 1 KiB, 256-byte steps through 4 KiB, then powers of two through 64 KiB,
including header/alignment. This bounds small-value slack. Each region serves
one class, with a free-slot bitmap/list and live/prepared/free counters. A per-class
list of regions with free capacity finds space without scanning the arena. Return
an empty region to the segment allocator; fully empty segments enter the bounded
reserve or are freed. Do not promise physical RAM-page contiguity or compact the
operating system's memory.

Owned blocks have a 32-byte header: root handle (8), parent relative address (8),
descriptor offset in that parent (4), logical payload bytes (4), block kind (2),
flags (2), layout version (4). A root uses parent address zero. Shared-text blocks
identify a text entry instead of a root via the kind flag. Slot class/capacity and
state live in allocator metadata. Invalid addresses, counts and lengths are rejected
on import/recovery before any dereference.

A compiled root layout consists of its header, nullable bitmap, fixed-width fields
and 16-byte variable descriptors in stable field-ID order. A descriptor contains
kind/flags (4), length/count (4), and relative address (8); for a Dictionary field the
address of the shared entry.
Fixed-layout size must fit one 64-KiB block; large values live outside it. Schema
compilation reports an oversized fixed layout before data admission. A secondary index
has a limit of the same kind, a rule of the schema language and the same on every node:
a node of 64 KiB holds four of its widest entries, each String part counted as a copy of
64 bytes, and an index whose four widest entries cannot fit one fails the open with
`InvalidSchema` and the index named (`LatticeIndex` states the widths;
[ordered index](ordered-index.md#nodes-in-the-arena)). Numeric widths come from the
schema; do not widen all small integer fields to Int64.

An owned value takes no block and no descriptor of its own: its fields are flattened into
the fixed part of the entity or of the record that holds it, behind a presence bit when it is
nullable. Small strings, binaries and packed Lists <=64 bytes lie in the packed root tail when
the root still fits its block: the descriptor's Inline kind stores the root-relative offset and
the logical length. An index entry never points into a root: it holds a copy of a key
of 64 bytes or less and references the text entry of a longer one ("Index preparation
and traversal"), so a root that moves repairs no index. A partial update packs its inline
bytes in a fresh holder and computes new offsets. The end of the new holder bounds the
available capacity. Use the ordinary out-of-line placement when the value cannot fit.
The previous holder keeps its payload until readers leave. Dictionary text remains
independently owned. See [ownership across partial updates](arena-protocol.md#ownership-across-partial-updates).

Other variable values <=4 KiB payload initially use one suitable block. Larger values
use blocks with at most 65,504 payload bytes and a bounded directory of chunk
descriptors. A chunk boundary is not a semantic string/collection boundary: a character, or
the record of an element of a List whose elements hold no descriptor, may continue in the next
chunk, and decoders carry it across; the record of an element that holds descriptors lies
whole in one block, since a descriptor is never split. A partial update reuses unchanged
out-of-line branches. Repacking an edited collection may prepare new record blocks or
rebuild its local lookup. Full Save prepares a complete replacement without automatic diff.

Use segmented managed arrays of 4,096 root entries. Initial logical entry fields:
root address (8), last mutation position (8), key-descriptor address (8), lifetime
number (8), generation (4), type ID (4), state (4), reserved (4): 48 bytes before CLR alignment checks.
Each lifetime is numbered in the order of its insert, in every mode, before it is published: a
Durable master's journal reserves the number, which is the stored root ID of the root in its store
("Independent base, journal and recovery"), and a MemoryOnly master and a child count their own as
they take the entry. An enumeration skips a lifetime numbered after it began
([an enumeration](arena-protocol.md#an-enumeration)).
Assert actual layout in implementation tests; do not silently rely on an estimated
struct size. Root handle = generation UInt32 plus slot UInt32. Increment generation
on reuse; permanently retire a slot on generation exhaustion. Entry-array growth
adds a page and does not copy every entry. Generation is local lifetime protection,
not a second public object key or a durable revision.

## Collections and strings

A List has one of two forms, fixed by the schema. Elements that hold no descriptor are
packed by their stride and stored as the bytes of a Binary value: the descriptor's length is
those bytes, and the List lies inline, in one block or in chunks under a directory. Elements
that hold descriptors are records, each a structure with room inline for its values: the
descriptor's length is the count of the elements, and the records lie in one block when they
fit one chunk, else in chunks under a directory, every chunk but the last holding the same
number of whole records. Indexing uses chunk arithmetic/directory lookup; insert/remove may
prepare and shift the affected suffix. Never reorder elements to improve storage. Temporary
work remains subject to the memory budget of the instance.

Map and Set entries use the same packed or record storage as List elements. A Set entry
holds one member. A Map entry holds a key and a value in one record. Whole writes and
wire receipt select the form by count. Up to eight entries, lookup scans the compact
entries using the schema comparison. A whole replacement with four entries therefore
returns to compact storage. From nine entries, an open-addressed lookup uses linear
probing, cached hashes and entry ordinals at up to 70 percent occupancy. Slot capacity
fills a size class. Large lookups use bounded slot chunks under a directory.

The lookup is derived from the entries before the root is published, using the
instance's hash seed. Uniqueness is checked before publication. A prepared lookup and
its entries have the same ownership and retirement rules as the rest of the root.
[Arena layout and transfer](arena-protocol.md#stored-structures-and-root-transfer)

Plain strings preserve their original encoded bytes. Dictionary fields use one
database-wide content table with exact-text equality, preserving case/spelling even
when a field's search policy ignores case. No automatic Plain/Dictionary switching.
An index entry holds a copy of a text key of 64 bytes or less, whatever the storage
mode of the field; a longer key is shared, the index entry referencing the text entry
the root already references, and an indexed value is never moved out of the root
because it is indexed. A field that is part of an index therefore stores a value longer
than 64 bytes as a text entry, whatever its storage mode — for a Plain field a rule of
the layout compiled from the schema — and such an entry is found by its bytes, so equal
long values of an indexed Plain field are stored once
([index structures](../decisions/index-structures.md), the note of 19 November 2026). Each Text
descriptor contributes one reference from preparation through retirement. The
local writes lock protects the count. A retired owner releases a reference after
protected readers can no longer follow it. The table returns the stable ID after
freeing the current text blocks. Earlier relocation copies are retired separately
under their own epochs. The text table keeps paged writer slots, buckets and a
sparse address locator. Pages can be returned as their retained entries disappear.

Published text bytes stay immutable. Relocation publishes the current address of a
shared text through its locator. Root-owned movement repairs the owning descriptor
and child backlinks under the local lock of the writes. Readers acquire one whole
address under their existing epoch. Relocation preserves logical revisions and
canonical transfer bytes and writes no durable relocation record.

## Reader protection, publication and compaction

Use the proven [arena protocol](arena-protocol.md), with no publication barrier of the
database: a publication of several entities publishes its position only after every one of
them is stored, and a read does not take a stamp above the position
([the write batch extension](arena-protocol.md#bounded-writebatch-extension)). Reads are
protected by epochs and retired memory is freed later, as
the [arena protocol](arena-protocol.md#deferred-reclamation-16-november-2026) says (the
owner's decision of 16 November 2026): a read by key writes to no memory another reader
writes to on its ordinary path, a write being published does not wait for readers, and a lookup
runs while the publishing thread changes the index. The local writes lock protects
publication and changes to the allocator and text table, including maintenance. The
reader's epoch protects the storage it can reach through a root.

An owned read enters the epoch, looks up, copies and leaves. A deleted entry becomes
reusable only after the reads that could see it have left, so a read that took the
entry cannot follow it to a recreated key.

Ordinary reads protect a root while the engine evaluates or copies it. Both the
set by name and the class set lend a read-only view of one stamped root to a
synchronous callback. The class set uses a generated projection whose field handles
are bound to the actual schema. The callback takes a scoped ref struct and returns
an ordinary result. The compiler keeps borrowed values and read-only spans inside
the callback. A view holds the epoch until the callback returns or throws, including
when another write publishes a new state.

The caller keeps the callback short and avoids awaiting, yielding, I/O, external
waits and nested database calls. Copy reference keys and leave the view before
resolving another root. The engine does not guard against nested calls or preempt
user code. An open viewer can delay reclamation and the five waits that depend on it.
A fault refuses new views and keeps retired memory until close. See the
[protected view protocol](arena-protocol.md#protected-views) for position sampling,
memory lifetime and exception propagation. Unsafe caller code is outside the managed
borrowing contract.

Publication is one at a time under the lock of the writes and excludes no read. An
explicit WriteBatch is published so that no read takes one of its entities in its new state
before its position, and a read that begins at that position sees all of it: every entity of
the batch is stored with the stamp of the batch before its position is published, and a read
does not take a stamp above the position, so a read that meets an entity of the batch first
waits for the position ([write path](write-path.md#how-a-publication-is-made)). A read by key
reads one entity and is exact. A search or an enumeration that runs across the publication
is no snapshot: a step goes on after a take that waited, and it may return some entities of
the batch as they were before and others as after, as separate reads may. A child never
exposes a prefix of a batch nor advances its applied position past a part of one.
All read, index, scan and compaction entry points participate. Publication
only installs reserved values/nodes/descriptors and advances the applied position;
it does no I/O, validation, pool growth or user callbacks. Unexpected failure marks
the instance Faulted before reopening access. No partially published state is served.

While a master or child is Ready, a periodic worker offers a turn every 16 ms.
It enters the operation barrier, tries the local writes lock and rechecks admission
before changing storage. Reclamation and text maintenance share 64 work units.
A search of at most 128 units selects storage from a nonempty region strictly below
half live occupancy with an assigned compatible vacancy in an earlier segment.
The same search can select a live 32 KiB or 64 KiB block from a segment whose
published slots charge no more than one sixteenth of its capacity. A segment with
an allocated secondary index node is ineligible for this second rule. The destination
is an assigned compatible slot or an unassigned region in another active segment
with higher published slot charge, or a lower segment number at equal charge.
An individual block can progress when space is available for it. The empty reserve
remains available for normal allocations.

A prepared master write prevents relocation. The worker can publish one move per
turn and retires the old slot under its epoch. Secondary index nodes stay in place.
Lookups continue through their root handles and shared text IDs.

The total charge of retained relocation copies and the proposed destination fits
one 64 KiB slot. The target for local work is approximately 1 ms per turn, and the
measured full elapsed time includes runtime and scheduling pauses. Work proceeds
within one arena. [Reclamation and relocation](arena-protocol.md#reclamation-and-relocation)
describes the publication and lifetime rules.

Begin collection shrink after capacity remains >4 times live need for 5 seconds;
target <=2 times need. Reuse eligible holes first. Counters distinguish live bytes,
class slack, prepared capacity, retired/claimed capacity, free regions and empty
reserve. Allocation failure refuses the write before commit; compaction is not an
unbounded rescue wait. Native free and the OS working-set decrease are different events.

## Index preparation and traversal

The primary lookup is a hash table of the engine's own after the hash index of
Garnet/Tsavorite, read without locks while a write being published changes it (the owner's
decision of 16 November 2026, [index structures](../decisions/index-structures.md)).
Standard Dictionary is not the primary index. A declared secondary index is a B+tree of
the engine's own whose published nodes never change (the owner's decision of 19 November
2026, the same record), after LMDB's copy-on-write tree, the one-store publication of
ROWEX and LeanStore's walk by a new descent at the fence; the
[ordered index](ordered-index.md) tells how it works. No package takes part in either.
Physical indexes are rebuilt locally; no disk or replica images are persisted.
[Unique enforcement](../decisions/unique-indexes.md) is explicit in schema and checked
against final state in the ordered commit stage; any-null keys are exempt. Project
earlier operations in an internal commit group without copying the full index.
WriteBatch swaps/delete-and-reclaim are valid when every final unique key has one owner.

Reserve primary insertion capacity before commit. When the table is full the publishing
thread builds the larger table from the current one while readers go on with it, publishes
the new table by one store and retires the old one by the epoch of the reads. Charge both
tables and their references to the memory budget. Initial load sizes from captured counts;
later growth doubles capacity when needed. If the peak cannot be reserved, fail before
commit. Nothing grows inside publication.

A secondary index is kept by copy on write. Its entry is (key, identity of the root
entry), unique, so the entries of one key form a run ordered by identity. An entity has one
entry in an index over its fields, and in an index over the members of a collection one for each
different key of them ([ordered index](ordered-index.md#an-index-over-the-members-of-a-collection)). A write copies
each node it changes into a node reserved for it and publishes the copy by one store of
its address, with release semantics, into the live parent or into the root of the tree;
a reader loads every address with acquire semantics, takes no lock, checks no version and
never retries, and the replaced node is retired and freed after the reads that could
reach it have left. Nothing of a published node is written again but that one address.
An entry is a hint: a search reads the root of each entry of its run and returns the
entity only if its current state has the searched key, so a reader never finds an entity
under a key it no longer has, and an entity that had the key for the whole search is
found. The entries of a write are installed in the hold of the lock that publishes its
root, each by its own stores, in this order: insert the new entries, publish the root,
remove the old entries; the check against the root covers the moments between. A key
that compares equal under other bytes (another case, another scale of a Decimal)
rewrites its entry at its place in the order, by a copy of its leaf as every change of a
node is. Fixed values are copied into keys as their root stores
them; the stored form of a fixed value is written, and read, in one place, which the root
writer, the search key and the order of an index use. A text key of 64 bytes or less is
copied into the entry, whatever the storage mode of its field; a longer one references
the text entry its root references, and a node holds one reference for each such key
among its entries and separators from the moment it is written until it is freed (see
"Collections and strings"). Compound keys use schema order and explicit field
comparers; keys are not raw byte-memcmp tuples; a null orders after every value of its
part.

Index nodes and their text are prepared before the commit: in the hold that prepares a
write, the index reserves prepared nodes and places in the retired list for the need of
its publication — with p inserts and q removes prepared and unpublished, the most nodes
their publications can take from the tree as it is, each insert counted at the height
the inserts before it can reach and each remove at the height after all of them
([ordered index](ordered-index.md#the-reservation)) — and releases them if
the write is withdrawn. With the persistence step busy a prepared, unpublished write holds
them and no reader can reach them. A reservation the arena cannot hold refuses the write
for memory before its commit. Once a write has touched an index, its pool keeps a
standing reserve, the need of one change of key, counted in the prepared bytes and
against the memory limit and freed at the close; it is never the reason of a refusal:
before a write is refused for memory every index gives back what it holds above the need
of the writes prepared, and the write is tried once more without it. A retired node is a retired item of its own, with its bytes
toward the next look; freeing it releases the references to text entries it holds.

Comparison/hash has one schema-owned service across indexes, Map/Set and direct
lookups; the order of a secondary index is the order of the same service. Use accepted
.NET Equals/CompareTo semantics for floating-point values, with compatible NaN/zero
hashes. String comparison is Ordinal/OrdinalIgnoreCase, independent of UTF-8/UTF-16
storage. Comparison without case uses the versioned case table of the core
([strings](../decisions/strings.md), Q46), the same on every node; no .NET culture or
runtime table takes part. No comparison allocates a managed string.

Numeric lookup/bound parameters bind once to the declared field type using the
accepted allowlist: same-type values; in-range integer-to-integer; exact integer-to-
Decimal; and exactly representable integer-to-Float32/Float64. Extend it with exact
Float32-to-Float64 widening and Float64-to-Float32 conversion only when the finite
value round-trips exactly; NaN/infinity classes and zero sign are preserved. Continue
to reject implicit Decimal/floating conversion and floating/Decimal-to-integer
conversion, even for 42.0. Reject overflow and unknown codes or bits
for closed enums and Flags. Open declarations admit every in-range code. Unsupported
combinations require an explicitly typed caller value. This closes the shared
Q07.3.6 binding boundary without OQL or silent rounding. Null ordering and explicit
primary-key tie-breaking stay unchanged.

Enumeration and index traversal are a step at a time and hold nothing between two steps: no
node, no cursor, no slot of the protection. A step enters the protection of reads, walks a
bounded number of entries, takes each root by its stamp and rechecks it against the key of
the entry that led to it, copies what it returns and leaves; the entity is built outside.
Keep a budgeted set of the primary keys already returned or passed over, so updates, key
movement or delete/reinsert cannot duplicate a key during one pass; charge retained key
text too. Exhausting traversal memory/time gives an explicit error, not a partial success
disguised as a complete result. Offset skips matches, which are remembered and counted
once; Limit bounds returned matches. The live result set can change; no cross-call
snapshot is introduced.

An ordered traversal is the walk of the [ordered index](ordered-index.md#how-a-range-is-walked):
the entries between two search keys of the leading values and the bounds of the range, each
standing before or after every entry its parts equal; one descent to where a step starts, in
either direction, and the next leaf by a new descent at the fence. A step seeks strictly after
the last (key, identity) it returned, which it holds in detached form, a copy that owns its
text, so it returns no pair twice and every pair that is there throughout, also inside a run
of equal keys; the set of primary keys covers what the pairs cannot, a key moved ahead of the
walk and an entity created again. Internal continuation adds no public sort-key tie breaker or
keyset-paging contract.

### The hash table of the primary index

How the primary index (`Engine/Indexes/PrimaryIndex.cs`), its table
(`Storage/Hashing/IndexTable.cs`) and the overflow buckets of the table
(`Storage/Hashing/OverflowBuckets.cs`) are built, for a reader of the code. The text table
uses the same table for its text entries, under the lock of the writes alone; what follows
speaks of the primary index, the user that has readers.

**The table.** A main table of buckets of one cache line, 64 bytes, each of eight words, and
the overflow buckets of the same form that its chains link to. The first seven words of a
bucket are entries; the eighth links to an overflow bucket by its address, or is 0. An entry
is one machine word, read and written whole, so a reader sees it as it was before a change
or after it, never half written: the hash of the key in bits 63 to 32, the slot of its root
entry plus one in bits 31 to 0, and 0 for an empty word. The index holds no key: a lookup
compares the hash first and then the key the root stores, which the caller reads through the
slot (`Engine.Entities.EntityTable`). The table holds no reference either, so the collector
has nothing to trace in it.

**What is taken from Tsavorite** (`HashBucket.cs`, `HashBucketEntry.cs` and the walk of
`FindTag` in `TsavoriteBase.cs`): the bucket of 64 bytes with seven entries and a link; the
entry of one word; a lookup that selects the bucket by the hash, compares a part of the hash
stored in the entry, then the key where the record lives, and follows the link; the array
allocated pinned and its first bucket aligned to the line, as Tsavorite allocates its table
in managed memory; overflow buckets from an allocator of their own, apart from the main
table. What differs, for a table that only the thread holding the lock of the writes
changes, and for the root entries of this engine:

- The entry holds the slot of the root entry, not an address: the entry is the stable
  control entry of a root ([physical storage](../decisions/physical-storage.md), "Stable
  control entry per root"), and an address changes when a root is replaced or moved.
- It holds the whole 32-bit hash instead of a 15-bit tag beside a 48-bit address, so that a
  growth places every entry from the word alone, without reading a root.
- No tentative bit, no compare-and-swap and no latch: only the thread that holds the lock of
  the writes changes the table, and it writes a word whole with a store that publishes it.
  Several entries of one bucket may have the same hash; Tsavorite keeps one entry for each
  tag and chains the records in its log, which roots do not do.
- A delete clears its word, in the main table or in an overflow bucket. An overflow bucket
  stays linked until the table is replaced.
- The bucket is taken from the high bits of the hash multiplied by 2^64 divided by the
  golden ratio (Fibonacci hashing), so that keys whose hashes differ only in high bits spread
  as well. Bucket b of a table goes to buckets 2b and 2b + 1 of the table twice its size;
  Tsavorite splits bucket i into i and i plus the old size.

**Growth.** The main table grows by the count of entries alone, the chains by overflow
alone (`IndexTable`, "The capacity policy"). When the table is full, the publishing thread
builds a table with twice the main buckets from the words of the current one and makes in it
the room of every insert prepared and not published yet, while
readers go on with the current one, which nobody changes meanwhile because only the
publishing thread changes a table; it publishes the new table by one store and retires the
old one by the epoch of the reads, which lets go of it once the readers that could hold it
have left. Tsavorite grows in phases (`SplitAllBuckets` in `SplitIndex.cs`), with chunks
of the table split by the threads that meet them, because many threads change its index;
here the publishing thread builds the whole table within the write that needs the room, as
the decision on index structures selected ("serialize index mutations during the copy;
readers may continue using the old map").

**The version of a table.** Each table holds its version, which it is made with and which
never changes: the first table has 0, and a growth makes the next table with the version
after the current one's (`IndexTable.Version`). An enumeration keeps the version of the
table its position belongs to, and a step that loads the current table finds its version in
it, with no second load to frame, so the table and the version a step takes are always one
pair, and a step never applies a position of the old table to the new one. An insert or a
delete changes entries of the current table, which a step reads as they change, and not its
version ([arena protocol](arena-protocol.md#an-enumeration) says why a walk stays correct
through both).

**The overflow buckets.** They grow by themselves because keys of one hash cannot be told
apart by a larger main table: a main table that doubled until its overflow held every chain
took 139 bytes an entry for composite keys whose hashes collided. What is taken from
`MallocFixedPageSize` of Tsavorite: buckets in pages of a fixed number, a page being a pinned
array whose first record starts on a line; an address of a bucket that is its page and its
place in the page; the address 0 kept for none; a counter of the buckets given out, from
which the next one is taken, and a new page added when the pages are used up. What differs:

- Pages are added by the publishing thread before it publishes the writes that need them
  (`Reserve`, for as many buckets as the inserts prepared and not published yet may take),
  never on the path of a read, and `Take` refuses when `Reserve` has not made room.
  Tsavorite allocates the next page ahead and takes addresses with an interlocked add,
  because many threads take them.
- The number of buckets in a page is a sixteenth of the main buckets of the table, at least
  one, so that the overflow of a small table is small and that of a large one grows by large
  steps. Tsavorite's pages hold 2^16 records.
- The directory of pages grows by a copy that holds the same pages, published by one store;
  Tsavorite allocates its whole directory at once.
- A bucket is not freed alone: an emptied overflow bucket stays linked to its chain, whose
  next entries reuse it, and is let go of with its table when the table is replaced.
  Tsavorite has a free list.

**How a reader reaches a word.** Every way goes through a load with acquire semantics of a
store with release semantics that comes after what it makes reachable (the .NET memory
model, not that of x64):

- the table itself: the primary index publishes a grown table by one store, after every
  word, page and count of it was written, and a reader loads it with acquire semantics
  (`PrimaryIndex.Find`, `TableAndVersion`); its version is written by the constructor,
  before that store, and never changes;
- an entry: `Add` writes it by a store with release semantics after the insert wrote the
  root entry and published the root (`Engine.Entities.ChangePublisher`), into the main table
  and into an overflow bucket alike, and `ReadMain` and `ReadOverflow` load it with acquire
  semantics, so a reader that sees an entry sees the root entry and the root it names;
- an overflow bucket by key: the link to it, stored with release semantics after the first
  entry of the bucket, which a lookup loads with acquire semantics (`IndexProbe`);
- an overflow bucket by an enumeration step: `Taken`, the count of the buckets given out,
  which `OverflowBuckets.Take` advances with release semantics after the page that holds the
  bucket was added (`TryFindNext`; `Reserve` comes before `Take`);
- a page of overflow buckets: the directory, published by a store with release semantics
  when it grows, and otherwise a place of it that no reader reads before one of the two loads
  above (`OverflowBuckets.AddPage`). The reader reads the directory after that load, by
  `Read`, and finds the page in it.

## Write coordinator and revision semantics

[Operation identity and replay](operation-retry-protocol.md) precede
mutation. A retained terminal result skips preparation, persistence,
publication and replication. The following steps describe execution.
Writes are executed one at a time under one lock of the writes, with a group commit at
the persistence boundary (the owner's decision of 17 November 2026 to put the write path on a
proven source; the study of S09, part 2 names the sources). A call takes the lock once
and prepares its write in place: it looks the key up, checks its conditions against the
published state, encodes its values into prepared blocks and reserves everything its
publication needs. No other write runs meanwhile, so nothing has to be reserved against
another writer. A WriteBatch is prepared the same way, all of its entities in one hold,
member by member in their order. A complete member is placed from the root it was
encoded to when it was added. An update checks its revision condition against the current
root, then executes its commands in order and prepares a new root if any command changes
it. Changes are reserved and checked together on the state they leave. Which member
fails is judged in two phases. A batch through a child reaches the master as one request
and is prepared the same way. [Write path](write-path.md#a-write-batch)

The prepared write joins the open group. When no group is in the persistence step, the group
is handed to it at once; when that step completes at once, as in MemoryOnly, the caller
publishes in the same hold and returns its result. While a group is in the persistence step,
later calls prepare under the lock and form the next group — at most 32 writes or 8 MiB,
a larger write alone, never waiting to fill — and whoever completes the persistence step
publishes its group in order and hands over the next. A write to an entity that has an
earlier write not yet completed — prepared and unpublished, or itself waiting — waits
behind the latest such write, first in first out, and holds nothing while it waits; so
does a batch one of whose entities has one, and a single write whose latest such write is
a batch waits for that batch. It is prepared when that write completes in
any way, published, refused or cancelled, and is checked against the state published
then. In MemoryOnly this happens only while a write refused for memory is being
resolved. A write whose token is cancelled before its dispatch is never dispatched.
Prepared blocks stay valid until
they are published or abandoned, because nothing else can reach them. Everything is
released on a failure before the commit.

The persistence step is called under the lock and only takes the group; its work is behind
the task it returns. It assigns positions transactionally and, in Durable, awaits
PostgreSQL. Independent operations in one commit retain their own tokens and positions;
they do not become an application transaction. Publish each operation in order, with a
whole WriteBatch at one position. A committed-publication failure stops the instance,
including the checkpoint, until close/reopen recovers every committed operation.
The host process need not exit.

Each logical root change receives the operation position as its new revision component.
The opaque revision binds history, type/key and that position; a revision from another
identity cannot match accidentally. The entities of one WriteBatch share its position, and
after a failover that lost commits two masters have used one position. So the revision of each
entity also holds its member mark: the number of its member, from 1 in the order of the
members for a batch of two or more, and 0 for a single write and for a batch of one, XOR the
random half of the leadership that wrote it. The mark travels to a child with the root, and only
the state of a lost commit can share a revision with another one, by a chance of 1 in 2^32. The
rule is in the [write path](write-path.md#what-the-executor-does). For a caller it stays opaque: two revisions of one
entity can be compared for equality and nothing else — no order, no conversion to a
position, no meaning across entities. Recreated roots receive a new position. Confirmed
collection/absence no-ops retain root revisions but receive a durable result and stream
position. Full Save always replaces without equality detection; assigning a ready
scalar value is a mutation even if the value compares equal. No arithmetic commands,
automatic diff or automatic retry are added.

An entity type may declare a version field ([versions on the
entity](../decisions/mutation-commands.md#versions-on-the-entity-accepted-on-18-december-2026)).
No version is stored; a read fills it from the revision of the state it read: a `String`
version is the whole revision as text, an `Int64` version 64 of its bits. A replace, and a
delete given the entity, carry it as their condition, which the master checks against the
current root as it checks the expected revision of an update. The composition and the
bounds of the `Int64` form are in the [write path](write-path.md#what-the-executor-does).

## Independent base, journal and recovery

The engine does the work this section describes: encoding, the checkpoint, recovery and
cleanup. It reaches the store through
the public provider contract
([Q09.6](../decisions/persistence-backends.md#a-public-provider-contract-and-a-second-provider),
the owner, 27 November 2026). The tables and transactions named here are the content
the PostgreSQL provider keeps for those operations. Another provider keeps the same
content in a form of its own.

The PostgreSQL provider has tables for the catalog, the leadership, the leaderships that
wrote something with the start of each, the control row (position, last stored root ID,
admission state), the journal partitioned by sequence, the saved base with its position,
and operation receipts. A base row is keyed by `(type ID, canonical primary key)`, a key
longer than 2,048 bytes by its SHA-256, and holds a provider-local Int64 stored root ID
and the root image with its last mutation sequence; the layout version and the schema fingerprint are saved once, with the position.
Stored root IDs are not public keys or native handles. The master reserves IDs for
insertions from a transactional counter and records them in journal effects;
reinsertions allocate a new ID. A checkpoint removes the row of a deleted root by its
stored ID, not by SQL text collation. Primary-key uniqueness/equality is enforced by the engine's
schema comparer; preserve the stored spelling on updates through equivalent keys.

A journal effect that inserts or replaces a root carries the root image a child loads
([one root image](../decisions/checkpoint-and-journal.md#one-root-image-and-a-checkpoint-from-the-arena),
the owner, 14 December 2026): the layout version, the payload and the values out of
line, in the stored byte order, as [Transfer order and checks](arena-protocol.md#transfer-order-and-checks)
describes. Dictionary text travels as bytes for each reference and is shared again on
load. Replay checks each image against the layout and checks its key, as a child does;
the SHA-256 of the entry protects the rest. An update carries its commands, a delete its
key. A change of layout version makes the journal of the earlier version unreadable
until a conversion exists; none is built yet. The stream of replication carries stored
bytes in the layout and byte order the Hello has checked (decided after the studies of
S10 and S11). The layout is one version for the node, carried in every block header and
root envelope and in the low 16 bits of the Hello's layout format, and raised when the
same schema would compile to bytes an earlier build reads otherwise: 2 since a field
that is part of an index stores a value longer than 64 bytes as a text entry, so builds
of the two forms refuse each other at the handshake. No CLR object image or native
address is a durable format.

Use SHA-256 for persisted-root and complete journal payload integrity. A frame of the
replication transport carries a CRC32C over its header and body (decided after the
study of S10, 17 November 2026). Length/version checks precede decoding. Specify
the digest over header identity/version/length plus payload, excluding the digest
field itself. This avoids machine-dependent checksums or checksum-algorithm negotiation
in format 1; its CPU cost belongs in readiness/write measurements.

A foreground journal transaction contains complete effects, token,
position, the leadership that wrote it and transaction boundaries. An effect keeps the plain
number of its member; recovery makes the member mark of the state from it and from that
leadership, so a state replayed by a later master has the revision its writer gave it. Large payloads are fragmented with length and
digest; header/fragments/receipt/cursor commit atomically. Schema-invalid or incomplete
transactions are never replayed partially. Positions come from provider control inside
the commit transaction, not a nontransactional SQL sequence.

What exists, by the same decision: a background checkpoint writes the images of the
roots changed since the last checkpoint, read from the live arena under the protection
of reads, one row per root, in bounded transactions that check the leadership, and moves
its position only after the last of them committed. It starts after
`CheckpointJournalBytes` of journal since its position or `CheckpointAge` after the first
change, both options of the instance; a graceful close finishes the checkpoint in progress
without its pauses and then saves what the base is still missing, and a failure of that
save loses nothing, since the journal behind it stays. Images written while writes go on may be newer
than the position. A master reopens into a new arena, keeping no secondary index
meanwhile: it loads the images of the base in runs, checking each as a child does and
publishing a run of up to 1,024 roots at once, each with its own last mutation, replays the
journal after the position and skips an entry whose root image is already at or past its
sequence, the same rule a child uses on load. It then builds each index once from the
live roots ([ordered index](ordered-index.md#the-build-after-a-load)) and becomes Ready.
A damaged image, a base that does not match the catalog or the layout, and a value of a
unique index held twice after the replay are a damaged store. A save never stores a root
whose row it removes, and the saves and moves of the base take effect in the order the
checkpoint makes them, even after one whose outcome was lost. The journal is partitioned
by sequence; partitions are created ahead of the commits that need them, so a commit
never waits for one, and a partition wholly behind the checkpoint position is dropped.
Receipts keep their own retention. [Checkpoint and loading](checkpoint-and-load.md) has the design and
says which of its loading steps are built.

Use one arena; on failure dispose it after readers drain and report recovery failure.

## Replication transport and initial loading

Use a long-lived full-duplex TCP connection to the configured master URL, with bounded
binary frames and asynchronous I/O. The host owns network exposure and optional TLS
termination/configuration; no message broker, service discovery or election dependency.
A node checks the structure of everything it receives, and that each fixed-width value
that is not null is a value of its type (Storage.Values.StoredScalars.Holds); it does not
validate the other values of fields again: [trust between the nodes of one database](../decisions/replication-and-hosting.md#trust-between-the-nodes-of-one-database).
The handshake checks compatibility, not identity: it authenticates nobody. That the
replication port is reachable only from the nodes of this database is a deployment
precondition, accepted by the owner on 14 November 2026; the engine adds no shared
secret and no TLS of its own. The handshake also checks the database name
(`DatabaseName`, decided by the owner on 19 December 2026): both nodes name their
database, and a child loads only from a master of its own name. The name keeps a child
from loading another database through a wrong address; it is not a secret and is no
protection against a peer that lies. A child's open has a finite, configurable timeout for
each wait: when the master cannot be reached, or no byte arrives from it while the child
waits, for that time, the open fails with Unavailable and the instance closes; a load that keeps
arriving is not ended by it, and the cancellation of the open call bounds the whole open
(decided after the study of S10, 17 November 2026).
One connection multiplexes replication, write forwarding, advisory locks, status
and acknowledgments. Control frames have priority between bounded data frames.
Embedded master reads/writes
invoke the same engine directly without transport or a mandatory local child.

Frame header: magic UInt32, protocol version UInt16, kind UInt16, flags UInt32,
body length UInt32, correlation ID UInt64, stream sequence UInt64 (32 bytes); body has
an integrity checksum. Hello binds database identity/history, schema fingerprint,
wire/layout compatibility, role, the instance of the child, what it has applied, and the
database name. Reject unsupported formats before allocation.
The frame protocol version is 8. A different version is a malformed frame.
Hello carries 172 payload bytes. HelloReply carries the same 172, and after them the
leaderships of the master, oldest first: for each its number and its start, two
little-endian 64-bit integers, at most 1,000 of them. A MemoryOnly master sends none.
A child refuses with `Unavailable` a reply whose leaderships do not ascend in both
members. After the role comes the
heartbeat interval in milliseconds as a little-endian Int32: how long the peer
may send nothing before it owes a `Heartbeat`. Each node asks for one third of
its own `PeerSilenceTimeout`, rounded down to whole milliseconds (1 through
28,800,000), so the values of two nodes need not agree. The master preserves
the order of the other checks, including role, then refuses an invalid interval
with `Refuse(Format)` before registration. An invalid interval in the reply
fails the child's open with `Unavailable`. The data wire format and root layout
remain unchanged.

After the heartbeat interval come 32 bytes that only a child fills: the number it drew
for its instance (16), by which a master finds an older connection of the same child, and
the leadership and the sequence of the last change it has applied (8 and 8, little-endian).
A child that opens holds nothing: its identity, history, fingerprint and position are zero,
and it is sent a load. A child that comes back names what it holds, and the master goes on
from its position or refuses it ([a connection on the master](#a-connection-on-the-master)).

Then comes the database name: one byte with its length, then
63 bytes, the name in ASCII and zeros after it. A length above 63 or a byte after the
name that is not zero is a malformed payload. A child names its database although it
holds nothing yet: the name is configured. A master refuses a Hello whose name breaks
the rule of `DatabaseName` with `Refuse(Format)`, and answers a Hello of another name
with its HelloReply alone ([a connection on the master](#a-connection-on-the-master),
step 2). A child refuses a reply whose name breaks the rule as it refuses a master that
names no database, with `Unavailable`. It then compares the master's name with its own:
a difference ends the open at once with `InvalidConfiguration`, whose message names the
address of the master and both names; the instance is closed, nothing is loaded and the
child does not retry, since the same master at that address answers the same. The
refusal is the child's: a `Refuse` could not carry the two names. A child makes one
connection to its master at a time and that connection carries everything, so the one check
covers the load, the stream, forwarded writes, lookups and locks. Each connection repeats it: a child
that comes back to a master of another name says `MasterRefused` in its state and tries again,
also when it asks for a load.

**The order of the checks** (`Replication/HelloCheck.cs`): the first that fails gives the reason,
so what no load mends comes before what a load mends.

1. The formats: the wire format, the layout format with its byte order, and the version of the
   case table. They are compared for equality and nothing is converted. Two nodes whose case tables
   differ would hold different keys equal, and two whose layouts differ would read each other's
   roots wrongly.
2. The name of the database, so that a child of another one learns that, whatever it holds.
3. The role.
4. The schema, of a child that has one. It names it also when it asks for a load, because it keeps
   its schema for as long as it is open.
5. The database and its history, of a child that comes back.

Whether the master can go on from the position of the child is decided after these, under the
lock of the writes (`Children.Capture.Resume`).

**Advisory lock frames.** A ready child sends LockRequest (16). The master
returns LockReply (17). Each uses one frame, zero flags and zero header
correlation ID. The payload starts with one kind byte and an unsigned
64-bit acquisition ID. These IDs increase for new acquisitions on one
connection, independently of write IDs. Cancel and release use the
original ID. Fixed-width fields are little-endian.

An acquisition adds a mode byte, a signed 64-bit duration in ticks, an
unsigned 16-bit byte count and that many bytes of strict UTF-8. At most
65,512 bytes of name fit beside the 20-byte prefix and four-byte checksum.
A grant adds two unsigned 64-bit fields for history and published sequence.
Other messages end after the acquisition ID. Only a busy reply establishes
contention. A retired reply confirms that the identified request no longer
owns or awaits a lock. See [advisory locks](../decisions/advisory-locks.md).

Data frames are <=64 KiB; a larger transaction is fragmented, its first frame announces
its length, and a child applies it only once all of it has arrived. A transaction begins
with its sequence (UInt64), the length of its effects (UInt64) and the number of its
effects (UInt32), from which a child reserves the estimate of the transaction before it
reads them. A transaction is checked by the check of its frames, its announced length, its
sequence, which follows the one before (decided after the study of S11), and the number
of its effects, which its length has to be able to carry, before anything is reserved for
it, and which has to be the number the child reads; a transaction whose number fails
either is malformed. ACK means **applied to data and
indexes**, not merely received by the socket: a child sends `Applied` with a sequence for
each burst it received once it has applied all of it, and never a sequence before R. A
child sends no success ACK for a partial WriteBatch.

A transaction counts as sent to a child when its last frame has been added to the
connection, before the socket has taken it. A child is therefore believed about a
transaction as soon as the master has queued its last frame; an Applied of a transaction
whose last frame is not yet queued ends the connection.

One shared RAM history holds changes needed by connected children and
registered captures. The publishing thread encodes each transaction once
under the writes lock. A sender takes a frame of bytes into its connection
buffer under protection against reclamation and releases that protection
before any network wait. The master never waits for a child's acknowledgement
to publish a write. A child that loses its connection keeps its claim within
the same limits and goes on from its position once it is back. A child that exceeds the
byte or age limit loses its claim and needs a full load; while a child loads, no age counts
against it. An already open child can serve local reads at
its last applied position. A wait for a later position cannot succeed
there until it catches up. PostgreSQL is never a child catch-up source.
See [the tail of the children](#the-tail-of-the-children) for ownership
and the physical memory bound.

Initial transfer uses a fenced capture, registered in one hold of the lock of the
writes: it takes S, the published sequence, the fence of root slots and its cursor into
the tail. Copy each root coherently under its protection, one root at a time, including
owned blocks and required shared text. Copy bytes into bounded send buffers under read
protection and release that protection before I/O. Capture retains no slot, deleted
root or deletion mark (decided after the study of S11).
No address and no block number travels: the child stores received bytes through its
own allocation, which writes every location (decided after the study of S10). Each
Dictionary text reference carries the encoded text, which is resolved in the receiving
node's text table. Do not pin old payloads for the
entire snapshot or hold read locks over the network. R is read in a hold of the lock of
the writes after the last root was copied, because a root can carry a sequence the
published clock does not show yet. `LoadEnd` carries S, R, the number of
roots sent and the operation generation the master confirmed last, which it reads without
waiting for the store ([expiry, cleanup and crash ordering](operation-retry-protocol.md#expiry-cleanup-and-crash-ordering)).

Wire format 11 forwards a write with its operation ID and its expectation, a revision or
an `Int64` version, and carries status lookups and replay; a forwarded write carries no
position ([the requests of a child](#the-requests-of-a-child-on-the-master)). It keeps the existing frame envelope and whole-root layout
version 2. Lookup keys travel in schema order. Each integer uses eight
bytes, a Guid uses its 16 bytes in .NET order, and a String carries
UTF-8 byte count as UInt32 followed by those bytes. The reader
accepts a count up to Int32.MaxValue per part. Numeric words are
little-endian. Compute checked aggregate lengths with 64-bit arithmetic.
An earlier format fails the handshake.
Whole roots transfer Map and Set entries in the List encoding. The receiving node
chooses the resident form by count and builds its own lookup with its local seed.
Uniqueness is part of the transfer structure and is checked even if a newer local
root already covers the effect. [Root transfer and checks](arena-protocol.md#transfer-order-and-checks)

Each captured root carries the sequence of its last mutation. A loading child is sent
its stream after `LoadEnd`, on the same connection, from S. A Write effect carries the
root in the load format, a Delete the type id and the key, a write that changed nothing
only its position. The child applies a copy and an effect by one rule, under its lock of
the writes: a state of a key at sequence s is skipped when the child holds that key with
a last mutation not earlier than s; otherwise a Write inserts or replaces and a Delete
removes the key if it is held. The child addresses an entity by the key in the root,
never by a slot of the master, so a key that arrives twice in a load is resolved by the
rule. A deleted entity cannot come back, because its delete is in the tail and the tail
is applied after every copy; a recreated entity has a later sequence than anything of its
earlier lifetime; roots inserted outside the fence arrive through the tail. A transaction
is applied whole: one of its effects can be skipped while another is applied, and a
transaction is never skipped whole by the sequence of one effect. Before placing
a full root, the child makes room to record it for rollback. A failed list growth
therefore leaves no unrecorded root or handle. Publication and rollback discard
oversized preparation containers without allocating. A later preparation
recreates them under the writes lock before taking ownership of roots or
reservations. The allocation belongs to that later attempt.

The clock of a loading child starts at S. Reads are enabled once the complete
state and local indexes cover R, and the child is Ready when it has applied R.
Live changes after R continue through
the same ordered application path. A Write of the stream whose root does not carry the
sequence of its transaction is refused with its whole transaction. The bootstrap
experiment tested the earlier state-selection model with deletion watermarks, which the
owner withdrew on 17 November 2026; binary/shared-block integration remains a release
test.

A sparse committed effect names the type, key, member mark, sequence of the
root it extends and the ordered actions that changed the entity. Forwarded requests and
sparse effects use the common checked lookup-key encoding. The lookup spelling can
have a different byte length from an equal stored key. The stored-value limits
apply to root values and command operands. Operands carry resolved List positions
or Map and Set presence requirements where an edit needs them.
A new hashed lookup is built for the resulting count and an unchanged lookup can be
shared whole. Each child applies these effects in its own physical form, with the
same compact-to-hashed and hashed-to-compact thresholds.

During catch-up only, a root whose last mutation covers the effect's sequence can
skip it, after the entire body has been validated. An older root must be the exact base.
An absent root leaves a temporary type-and-key marker until a committed Delete, even
if a whole Write appears before that Delete. The marker changes are applied with the
whole transaction. Retained keys, table capacity and staging are bounded by the child's
memory limit as a separate loading buffer. A child with unresolved markers at R or
without space to finish the load fails before Ready. Both successful and failed loading
release the temporary buffer.

During live application a wrong base or an impossible resolved action is divergence.
The child checks the rest of the transaction first. Invalid wire structure follows the
protocol failure path. Verified divergence faults the child at its prior position
without publishing any member of the transaction.

Controlled resource refusal during load ends open with `Unavailable`. After readiness
it pauses the follower on the same connection. A frame that needs new assembly backing
is validated and reserved before its bytes are consumed. A complete transaction that
cannot be applied gives up its partial preparation and keeps its assembled body valid.
This can hold the receive buffer for a single frame or charged pieces for several
frames. The follower keeps serving local reads at its prior applied position. It
acknowledges a transaction only after publication and resumes in order when useful
capacity returns. A previously applied position can still be acknowledged. Close or
an observed connection end ends the pause with its connection, and the child
[comes back](#coming-back) and is sent the transaction again. The engine can
remain paused without reading past the held frame. Delivery limits on the
master still apply during the pause. A child whose position the master no longer
holds [loads the database again](#loading-again).

**Decided by the owner on 14 November 2026:** children that start together are loaded
in parallel, not one after another. A deployment of 5–10 children has to come up on
default settings. Each capture has its own S, its fence of slots and its R. All of
them read the shared live stream, which is retained from the earliest S still in
use. The owner withdrew deletion watermarks on 17 November 2026. The number of
captures that run at once is an option, 10 by default. A child beyond the limit, or one
whose capture cannot reserve its buffers within the memory budget, waits
before its capture is registered; that wait is part of its open timeout. The earlier
starting value of one capture at a time is withdrawn. The bootstrap experiment covered
one capture; several at once, and their cost to the master's readers and writers, are a
release test.

A full reload replaces the data of a child in the same instance, with one arena: the child
leaves Ready, its reads end, the old arena goes, and only then the new one takes memory
([loading again](#loading-again)). A read that begins meanwhile waits on the thread of its
caller until the reload has taken `ReloadReadTimeout`, two seconds by default. A child process that restarts
always starts empty. A master that no longer holds what the child lacks, or has another
history, requires a full reload; an ordinary restart of a durable master preserves the
history, but not the changes it kept in memory for its children. Keeping those over a restart
would need a mechanism of its own in the store. That is a possible later step and is not built.

A child forwards a write as a request on its one connection. For a complete write it
sends the encoded root. For an update it sends the key, condition and original ordered
commands with schema-encoded operands. The master checks the request and executes it.
A write batch is one request, checked member by member and executed as one write.
The batch input and workspace are charged to their owner on each node. A slow receive
or apply step can hold delivery blocks on the master even when it keeps committing.
The encoder writes directly into the delivery tail. Physical blocks held for a cursor,
reader, capture, an in-progress transaction or reusable spare are counted once, outside
instance admission. Committing a transaction updates logical `PendingDeliveryBytes`.
A spare or current block can remain held after logical pending bytes reach zero.

An earlier forwarding measurement recorded these capacities before instance admission.
For a forwarded batch of complete writes of B bytes, the child holds about B bytes
of managed memory from commit to reply and 2B while writing the encoded members.
An update holds object snapshots of its operands, whose size depends on their types
and values. For complete writes the same batch is held on
the master in that run as B for the request from its first frame to the
outcome of the batch, B in the tail of the children and about 450 bytes a member of
records — the member, its entry in the set of entities, the text of a String key, its
change, its entity type and some five places of the retired list — beside B in the arena;
measured with 100,000 users of the fixture, 96.9 MB were held at B = 17.2 MB, about 5.6B,
and afterwards each child keeps the pieces of the buffer of its stream, charged to it, until it
needs memory or its connection ends (Assembly). A large batch holds
back the later requests of its child until its last frame is sent, the child's
acknowledgments passing between its frames, and the master reads no frame of that child
while it checks the batch and prepares and publishes it. The reply of a forwarded write, a
refusal as a success, is recorded before the write leaves
the master's write path and reaches the child before the transaction of that write. A
master that closes or faults ends each connection in order: its recorded replies, what it holds
for that child, one frame Closed, the end of its sending side; then it waits for the
child to end its side, within a bound. A valid Closed confirms that the
master did not execute unanswered requests and never will. The child
uses this evidence only before the [request's deadline](#a-write-through-a-child).
An orderly end of the byte stream alone says nothing about execution.

A successful reply for a request with updates includes a low-bit-first bitmap in
original command order, including no-ops. The receiver checks its count, size and
padding against the correlated request. Replies without updates keep their short form.
An open child completes a forwarded write and exposes its command outcomes after the
child applies the position. A close of the child before it has confirmed the write as
applied, a timeout, a fault or an indeterminate outcome does not expose the bits.

Related requests carry an opaque position, which includes its history, and wait for it
once on the serving node with `WaitForPositionAsync`: a fixed target and a finite timeout.
The reads that follow on that node see that position or a later one. A write carries no
position. No all-child barrier or snapshot.

## Replication inside the engine

How the types of the engine make the transport and the loading above, for a reader of the
code. The head of each type keeps what it is for, what it guarantees and what protects its
state; this section walks through it.

### The listener of a master

`Engine/Children/ChildListener.cs` accepts the children, `Engine/Children/ListenSockets.cs`
opens the sockets it listens with. The engine authenticates nobody there: whoever reaches
the port can load the whole database.

**Where it listens.** A host name is resolved while the open waits, before the master
listens, within its OpenTimeout, the caller's token and the close. The master then listens
with one socket at each distinct address the name resolves to, all at one port, or its open
fails: by the first address alone a master could be Ready where no child reaches it. An
address the system says the machine does not have is left out, because no child could reach
the master there, and `localhost` can resolve to `::1` on a system without IPv6; a name with
no address of the machine fails the open. Any other failure fails it too, with
`InvalidConfiguration`, the address and the reason of the system. For port 0 the system
chooses the port at the first address bound; when another program has it at one of the
addresses, the master closes what it opened and chooses again, ten choices in all. Windows 11
and Windows Server 2025 refuse the one bind that meets the end of their ports while a socket has
the last of them, with the error of a system out of buffers: the master asks once more, at once,
which is none of the ten choices. They refuse a connect in that way too, and a connect that goes on
over the end as an address in use, when they still remember a connection from the first port to the
same server, as they do for two minutes. That socket is refused again every time. So a child whose
connect is refused with either error, and the provider, ask once more, at once, by a new socket and
within the same attempt; a second refusal fails the attempt. When a name has several addresses,
only the failure at the last one is reported, so when that is another error, a child refused with
an address in use at an earlier one does not ask again, nor does the provider after either error:
the attempt fails and the usual pause follows. For a bind an address in use still means that the
port is taken. `0.0.0.0` is every IPv4 address and `[::]` every address of both families.
`ListenUri` reports the host as given with the port: the master cannot know which of its addresses
a child reaches. The sockets are exclusive (`ExclusiveAddressUse`), as they always are on Linux:
Windows would otherwise let a master listen at a wildcard while another program has the port at one
address, and the children that connect there would reach that program.

**Accepting.** Each socket has a task of its own that accepts until the master ends. A failure
that concerns one connection, reset by its peer before it was accepted or not set up, ends
that connection, and the next is accepted at once. After any other failure of a socket, such
as the system running out of sockets or buffers for a moment, its task pauses 100 ms and
tries again, so that a failure that lasts keeps no processor busy. A connection that comes
meanwhile waits in the queue of the system. The master stays Ready; a child it cannot accept
fails its open after its own OpenTimeout, and nothing else reports it, because the engine has
no diagnostics of the listener yet.

**The stop.** A close or a fault of the master stops the listener. There is one stop: whoever comes
first begins it, and every later call joins its task (ChildListener.StopAsync). It runs on the thread
pool, so the thread that faults waits for no connection and carries out nothing of one. A fault after
which the master cannot account for every outcome, its retirement being uncertain, resets every
connection at once, also when the orderly stop has begun.

The stop ends the connections, waits until each accept has ended and only then closes the
sockets, so the address is free for another master although a Faulted one is not closed.
Closed under an accept that has just taken a connection, a listening socket of Windows can
leave that connection open with nobody to serve it: 39 of 125 connections in a probe that made them at
that moment, and none when the accept ended first. The child would wait for its answer until its
OpenTimeout.

**The reserve of descriptors.** Connections that say nothing leave the last quarter of the
descriptors of the process free, because the .NET runtime ends a process that has none left.
A new descriptor gets the lowest free number, so the number of an accepted socket says how
full the table of the whole process is at least, whoever opened the others: another instance
or the application. When it lies in the last quarter of the limit, the task of that socket
accepts no other connection until this one has said its Hello or has ended; the stop ends
it too. The task waits for that very connection: waiting for any silent one would take one
descriptor more than was freed, each time. The master refuses nothing: the others wait in the
queue of the system, and only once that queue is full can a connect fail. The other sockets of
the listener accept as before, and a child that has said its Hello is neither counted nor
limited, so children can fill the reserve.

The limit is the soft limit of open files in `/proc/self/limits`, read when the listener
starts; the runtime has raised it to the hard limit by then. A limit that is unlimited or
cannot be read is no bound. Windows has no such limit, and on macOS there is no bound. The
quarter is no option: the limit belongs to whoever runs the process and is set there, and a
child sees the wait only as a master that is slow to accept, within its own OpenTimeout.

### A connection on the master

`Engine/Children/ChildConnection.cs`: one connection that a master accepted, and the node
at its other end, from its Hello to the end of the connection. In its order:

1. The Hello. The peer has a third of the master's SlowPeerTimeout to send a valid one, on
   the clock of delivery; a peer that sends nothing, a frame that is not valid or not a
   Hello is disconnected, and nothing is sent to it. The time is for the whole Hello: it
   counts from the first read until the frame is there, and a byte does not start it again
   (ReadProgress). Bytes that have arrived when it ends are read before the master decides,
   so a master too busy to read ends no child whose Hello has come.
2. The check (Replication.HelloCheck). A peer the master does not accept is sent a Refuse
   with the reason and nothing else, and the connection is closed. Nothing has been
   registered for it. A child whose Hello names another database is sent the master's
   HelloReply at once, without leaderships, and nothing else, and the connection is closed
   in order, as after a Refuse, so that no reset overtakes the reply: it takes no turn, is
   sent no `Waiting` and no schema, and the master reserves no memory of a load and
   registers no capture for it. The child refuses the master for the name. The name is compared right after
   the formats and the rule of the name, before the role, the database, the history and
   the schema, so that a child of another database learns that the name differs,
   whatever it holds. Then the listener ends every older connection of the same instance
   (ChildListener.EndOlder), which the network may not have told the master yet, so that its
   claim and its locks are free; a connection that finds a newer one of its instance ends
   itself.

A child that comes back holds a database, and its connection goes from here to its stream
(ResumeAsync). Under one hold of the lock of the writes the master decides whether it can
go on from the position of the child, and registers its cursor there (Capture.Resume): the
leadership of the position has to be one the master knows that did not end before its
sequence, the sequence has to be published, and the tail has to hold the change after it
([the tail of the children](#the-tail-of-the-children)). Otherwise it is refused with
`Refuse(Position)`, for it needs a load. It takes no turn, so `ConcurrentChildLoadLimit` does
not hold it back, and no schema and no root is sent. It is registered first and takes the
memory of its buffers after that, in the line of memory with the pieces of requests, ahead
of the loads that wait at their turn, within OpenTimeout, so that what it lacks is held
from the hold that decided. The HelloReply and
a LoadEnd without roots answer it: S is its position, R the sequence published when it was
registered.

For a child that loads:

3. The turn (LoadTurns): at most `ConcurrentChildLoadLimit` loads run at once, and the
   others wait in the order they came, with the buffers of the handshake only. Each turn
   that frees for another sends a waiting connection one `Waiting`; the master's OpenTimeout,
   counted from the later of its arrival in the line and the last turn that freed, ends it
   by reset. At its turn the connection reserves the memory of its load in one piece and
   gives it to its buffers; while the budget cannot hold it, the oldest such load waits for
   released memory, within the same OpenTimeout, and the others wait behind it. A child
   sends nothing until its HelloReply, so a receive kept pending from the Hello sees a child
   that leaves, and the connection gives up its place or its turn. The turn frees once its
   capture has ended (Capture.End); a connection that ends before then frees it last, once
   its registration has ended and its buffers are released, so that the next load never
   starts beside a capture or memory still held for this one.
4. The registration of its capture (Capture.Register), under the lock of the writes: its
   start S, its fence and its cursor in the tail. The master goes on writing.
5. The load: the HelloReply, the Schema frames, the roots in Blocks frames, and LoadEnd
   with S, R and the number of roots sent (Capture.End gives R). The capture copies one
   root at a time under the protection of reads into the buffer of the connection and the
   frames are sent after it has left the protection; no lock and no slot of the epoch
   table is held while bytes are sent. A root the buffer cannot grow for within the budget
   is copied again once the load has waited for that memory outside the protection, as it
   waits at its turn but ahead of the loads waiting there, with the child watched as there.
6. The stream, as long as the child is connected (DeliverAsync): every transaction of the
   tail after S, in their order, the first ones those the child applies before it is
   Ready, cut into Transaction frames, and the replies to the writes the child forwards;
   and, beside it, what the child sends (ReceiveAsync): what it has applied, which lets
   the tail release what every child has applied, and the writes it forwards, which the
   receiver submits to the write path (RequestReceiver). Both directions
   also carry lock messages and heartbeats. Waiting for a grant or settlement leaves the
   receiver free. The two run as two tasks, one
   sending and one receiving on the connection; the end of either ends both, but for the
   end of the master.

Every end of the connection ends the registration, whatever the step and whatever the
reason: the child closed or vanished, a send or a receive failed, a frame was not valid,
the child acknowledged what it cannot have applied or forwarded a write that is not valid,
or the master closes or faults. What it leaves depends on how it ended:

- A child that ended the connection in order has closed. It leaves nothing: the master holds
  no change for it. Therefore a child ends its connection in order only when its instance
  closes, and by a reset when it lost its master and will come back.
- After every other end, a reset, a silence or a failure, the child may come back. In the
  hold that ends the registration its cursor becomes its claim on the changes it has not
  confirmed. A child to which the load was not yet sent whole leaves none.
- Linux tells a process of a lost connection once, through the send or the receive that asks
  first, and the other one then finds the end of the stream or a closed connection. There a send
  that failed by a loss outweighs the end the receiver read; after an end in order it fails only
  because the connection is closed. Windows tells both of a loss, so there the receiver decides
  alone: a send that waits for a child that is behind fails by a reset after an end in order too.
- A child shuts down only its sending side before it closes the socket, so its end arrives in
  order also while bytes of the master lie unread at the child. The reset the system sends for
  those bytes follows and can fail a send of the master before the master has read the end, so a
  receive that such a failure cancels looks for the end before it gives up. The end can still be
  missed: when the child closes while the reading pauses or while it has bytes left to send, and on
  Windows often while the master is sending to it. The child then leaves a claim, which ends within
  its ordinary limits.
- The master infers all this from the connection; the child says no word of its close. A loss that
  reaches the master as an ordinary end costs the claim, and a child that lacks a change then needs
  a load: behind a proxy that ends a lost connection in order, or when a socket is destroyed on the
  Linux host of the master.

A master that closes or faults drops all claims with its last connection.

**Write replies.** The sender sends every write reply recorded for the connection before it frames its
next transaction, and between the frames of a transaction, since a reply has priority
there; a refusal as soon as it is recorded. So the child never receives the transaction of
a write it forwarded before that write's reply (Delivery.RecordedReplies, "The order that
matters"). A reply is sent whole: the frames of one reply are not interleaved with those
of another. The wake after a record is only a hint: when it fails, the sender finds the reply at the next
look it takes for its signs of life.

**The end of the master.** The stop of the listener begins at a close once the barrier has drained,
and at a fault right after its mark. It tells each connection to finish
(ChildConnection.FinishAsync). The connection registers no further write and waits until every
registered one has let go, which it does once its reply is recorded
([write path](write-path.md#forwarded-writes)). Then a connection in its stream has its sender
do its ordinary work to the end — the replies recorded, then what the tail holds for the
child, which no write changes any more — and add one frame Closed: the master closed or
faulted, and every write of the connection not answered before it was not executed and
will not be. Then it ends its sending side in order, which the child reads as the end of
the stream; the receiver goes on until the child ends its side, and from Closed on it
reads every frame of a request and drops it, with no reply. A connection before its stream
ends at once. The listener gives all connections one shared SlowPeerTimeout from the beginning of
the stop, then resets remaining sockets and joins their tasks. When the timer of that time cannot be made, it
resets them at once, and the close reports that failure. A previously started
send or history deadline, or the silence of the child, can end the connection
sooner.

**Why Closed is true when it is sent.** A forwarded write is registered with its connection before it
is submitted, and lets go only once its reply is recorded (Locks.MasterLockConnection,
Writes.ForwardedOrigin). The connection ends its registrations first. So once none is left, every
write it submitted has its reply recorded, and the sender sends all of them before Closed, because it
reads the finish before it reads the replies (DeliverAsync). When no reply of a write can be recorded
at all, for want of memory, the connection is reset at once, before the write lets go, and never says
Closed (Writes.ForwardedOrigin.Tell). Should that reset fail as well, the write stays registered, so the
connection says no Closed either. A request that was not registered was never submitted. A reply
the receiver records itself after the sender has sent its last one, the refusal of a request that
came too late, is not sent; its request was not executed.

At a close the drained barrier has ended every write already. At a fault the connection waits for
them, and the wait ends: a write that may be in the store gets an indeterminate outcome, the others
are refused, and a call to the store ends with its attempt. Should it last longer than the shared
time all the same, the connection is reset without Closed. So it is, at once, when a failure leaves
[retirement integrity uncertain](arena-protocol.md#reclamation-and-relocation). The child cannot
infer nonexecution from the absence of a reply.

**The waits.** A third of SlowPeerTimeout bounds the Hello. A child sends it as soon as it
has connected; OpenTimeout, raised for a long recovery or for children that wait for a turn,
would give a silent connection as long. OpenTimeout bounds the wait for a turn and the wait
for the memory of a load (step 3). SlowPeerTimeout bounds a
master's stalled send, including a refusal, schema, base data or a reply
when no change is pending. A positive socket send restarts that interval.
It cannot extend the time to confirm application. A child that builds its
indexes reads nothing, so a send to it can stand still for as long as that
takes. Therefore the bound rests from LoadEnd until the first Applied of a
child that loads (PeerDeadline.Suspend); a send that stands still then has the
whole interval again. The shared bound of the stop counts on.

`PeerSilenceTimeout`
bounds each wait for the next byte of a child in the stream (ReadProgress, by
the rules of [the child's own wait](#following-the-master)): every byte starts
it again, and only the time in which the master waits for bytes counts, not a
pause of the reading and not the work on what was read. The first wait begins with
the stream; for a child that loads that is when the system has taken LoadEnd. The
child gives its first sign of life when it has read LoadEnd, so what the sockets still
hold of the load, up to several MiB, has to reach it within that time. A path below about
1 Mbit/s needs more than the default of 30 seconds. While a request of the child is not
whole, the end of [the time its call has left](#the-requests-of-a-child-on-the-master) bounds
the same wait, whichever comes first. At the timeout the
connection is reset, and everything follows as on any loss. The child has its
own [deadline for a forwarded write](#a-write-through-a-child).

**Heartbeats.** Once the sender has sent LoadEnd and the transactions
through R, it flushes any pending work before waiting. After one requested
interval without a send, the same sender sends a single `Heartbeat` if
still idle. The sender checks work, shutdown and elapsed time on every
wake. A reply for another child can wake the shared signal but cannot
restart this connection's interval. A timed wait detaches from that signal
on timeout or cancellation. Send and shutdown deadlines apply as usual.

The sender of a child does the same for its master, between whole requests
(ChildSender). After a load it starts at LoadEnd with a heartbeat at once, so
that the child gives signs of life while it catches up and builds its indexes,
however long that takes; it sends no request before the child is Ready. It waits
neither for the application of a change nor
for memory, so a child that pauses there still gives its signs of life. One
timer for the connection wakes it. The sender sets it before each wait, for
what is left of the interval since the last send, so no wait makes a timer.

Kind 13 has no payload, zero flags and correlation ID, and the usual stream
sequence and checksum. A malformed or misplaced heartbeat ends the
connection: one from a master inside a transaction or a reply, one from a
child inside a request, unless the master has sent Closed and drops the rest of
that request. It changes no position, renews no claim on the history and
requires no acknowledgement.

**A child that is cut off and runs on.** Each node counts from the last byte it
received itself. The child sends at least every third of the master's timeout, so
the master's last byte from it is at most that much older than the cut. Silence
therefore ends the connection, and can hand the locks of the child on, no sooner
than two thirds of the master's timeout after the cut. The child notices no later
than its own timeout after the cut. So it learns of its loss at most

    child's PeerSilenceTimeout - 2/3 * master's PeerSilenceTimeout

after a lock may have gone on, beside the delays of timers and of the network: a
third of the timeout when both are equal, and before the lock goes on when the
child's value is two thirds of the master's or less, as the defaults of 20 s and
30 s are. Four things make it longer:

- The child is held up. Its time counts only while it waits for bytes, so a child
  that applies a change or waits for memory begins its wait after that. A frozen
  child notices only after it runs again.
- The network fails in one direction first. When it loses what the child sends,
  and what the master sends only just before the master gives up, the child has
  heard its master until then and learns of its loss up to its whole timeout
  after the lock may have gone on.
- The master ends the connection sooner than by silence: for a change left
  unconfirmed for its `SlowPeerTimeout`, because its system gave up a send, for
  a reply it had no memory to record, or for more history than its
  `PendingDeliveryByteLimit`, as a burst of writes right after the cut leaves
  even for a healthy child.
- The master stops, faults or is replaced. Its locks end with it, and the next
  master can grant them as soon as it is open.

In every case but the first the child still notices no later than its own timeout
after the last byte it received.

No write over that connection takes effect after its locks have gone on. The end
of the connection and the registration of a forwarded write take one gate
(Locks.MasterLockConnection): a write is registered before the end, and the locks
wait until it is published or definitely refused, or it is never submitted.
Behind a replaced Durable master the store ensures it: opening waits for the
transactions of the earlier master that hold the leadership number and then
advances it, after which no other transaction of that master can commit. So
once the holder has the name again with an exclusive lock, a write of the old
connection that a lookup does not find will not be published later. A shared
lock does not show this: it can be granted beside the shared lock of the old
connection, before that connection has ended.

A master checks the history claim, the send deadline and any shared
close deadline before each socket submission, including a partial send
or a final Closed. Previously admitted bytes can still arrive. A sender
reads the shared oldest timestamp and checks registration. Only possible
expiry requires the writes lock to recheck age and revoke claims, and a
sender takes it only when it is free, so no send waits for a write or
for a turn of the maintenance: a wait for it with every frame could
starve a healthy sender while writes follow one another. A write that holds it revokes expired
claims at its publication; after any other holder the timer or the
next send does. Revocation needs that lock either way.
Acknowledgement at or past the deadline cannot renew a claim.

**How the connection ends.** In order, when the master refuses the peer, when the child ended
it, and at the end of the master when the child ended its side within the time the
listener gives: what was sent arrives, then the end. By a reset otherwise, so that the end
of the connection leaves nothing waiting on the side of the master and its port is free
once the stop of the listener has completed.

### The requests of a child on the master

`Engine/Children/RequestReceiver.cs` puts each request a child forwards together from its
frames, checks it and submits it to the write path.

**What is checked, before anything of a request is used.** The correlation id of each request
is the one after the id of the request before, from 1: 0 stays the load and the stream,
and an id given again would be one still in flight. The frames of a request
(MessageAssembler); the first one holds the announced length and the whole head, the operation
ID and the time left, as a child sends them in one piece. Its body (ForwardEncoding): a time left that is positive and at most a
day, as a child's `SlowPeerTimeout` is, a kind of write, no expectation (a revision or an
`Int64` version) for an insert,
an entity type the engine stores, a key of that type, and for an insert, a
replace or an upsert a root of its entity type and a last mutation of 0, which passes the
check a child makes of a root received in a load (Replication.Load.BlockImport.Check), and
whose key is the key of the request, the text of a String key code unit for code unit. A
write batch (ForwardEncoding, from the wire format 5) is checked member by member in the
same way, and as a whole: a count of members its body can hold, no entity named by two
members (Entities.BatchEntities), nothing after its last member; it is submitted as one
write once every member has passed ([write path](write-path.md#a-write-batch)). The check of a
root holds each fixed-width value that is not null to the rule of the operands of a partial
update (Storage.Values.StoredScalars.Holds): a Boolean is 0 or 1, a Decimal has a scale of
at most 28 and no flag but its sign, a DateTimeOffset, a DateOnly and a TimeOnly lie in
their range, and an Enum holds a value its enum type allows, so that an index never
compares, and a journal never holds, bytes that no write could store. That and the
conditions of the write path are everything the master checks again: the other values of
the root were validated by the child, which is the same engine with the schema the handshake agreed, as a child trusts a
master's in a load ([trust between the nodes of one
database](../decisions/replication-and-hosting.md#trust-between-the-nodes-of-one-database)).
A request that fails a check is a defect of the peer: nothing of it is executed, and the
connection ends (ValidationFailed).

**The one answer without a check of the body:** a request announced longer than the memory
limit of the master is refused at its first frame with WriteRejected and Limit Memory, its
other frames are dropped as they come, and the connection goes on. For every other request
the bytes taken grow with the bytes received, never with the length announced.

**A piece the master cannot hold.** When the budget refuses the piece of a frame, the
receiver keeps the frame and reads nothing more from the connection. It asks the write path
to free what is retired and no read can reach, and what the reads in progress hold once they
have left, which is what wakes the piece when only they hold its memory. One wait of the write
path on the thread pool does that for every piece that waits, oldest retirement first, so that
what a read that leaves early held is freed then, though a later read still holds what was
retired after it; the wait ends once the reads have left or no piece waits. The receiver
waits for the
bytes of the piece in the line of memory of the master, behind the loads already running
and ahead of the loads that wait for their first reservation ([the memory
budget](storage-and-maintenance.md#the-memory-budget)). Once they are reserved, the same
frame is taken. The wait ends at its bound (see a pause of the reading), which gives the
request up: its reply is Unavailable, it is not executed, its other frames are dropped and
the connection goes on. A status request or a single delete received whole in
that one frame needs no piece: it is read where it lies, and nothing of its body is kept
once it is submitted.

**The answers.** The write path records the outcome of every forwarded write as its reply
before the write leaves the barrier of the close ([write
path](write-path.md#forwarded-writes)): a success by the hold that publishes it, before
its transaction (Writes.WriteExecutor), a refusal where its outcome is given
(Writes.ForwardedOrigin.Refuse). The receiver awaits nothing of it. The sender of the
connection sends them (Delivery.RecordedReplies). A status request is answered Unknown while the
master is not Ready, also once it is faulted or closed. A reply holds its bytes of the budget until
it is among the frames to send ([the memory
budget](storage-and-maintenance.md#the-memory-budget)). Two kinds are uncharged: the reply of a
status request or a single delete read in place while the budget holds no room for it, and the
refusal of a request the receiver itself refuses for memory or gives up. The reply of such a
delete is owed from its admission, long before it is recorded. While an uncharged reply is
owed, the receiver executes no further request (see a pause of the reading), so a connection
owes at most two: the reply of one request in execution, and the refusal of one given up behind
it. A request whose answer the master holds in memory takes that slot of the refusal with its
answer: on a MemoryOnly master a status request, or a repeat of an operation whose receipt holds
its outcome; a Durable master keeps its receipts in its store and has no such request. A reply
recorded once the connection sends no more is dropped with its charge. One that cannot be recorded
gives its bytes back, unless another is recorded in its place. A request
received whole is a submitted write: it runs although the connection ends, and its reply is
dropped then; an incomplete request is dropped.

One thread at a time uses a receiver: the task that receives on the connection. The submit
holds the lock of the writes for as long as one write takes in memory, and waits for
nothing else: a forwarded write is never resolved on the receiving task ([write
path](write-path.md#the-refusal), step 3), so its wait for memory runs off it, and the
Applied and the later requests of that child go on meanwhile. They wait while a batch is
checked, every root of it on the receiving task, and prepared and published in one hold of
the lock of the writes, while a piece waits for memory, and behind a request whose reply is
uncharged.

**Memory.** The pieces a request is received in and the import that checks its roots are
buffers of the connection, charged to the budget of the master (MessageAssembler,
Replication.Load.BlockImport). The receiver charges a batch for the count of members its
head announces, PerUnitBytes and PerMemberBytes for each, right after the head, before
anything is made for its members, and an update for the array of its decoded commands before
the request registers; the commands are read into an array that grows as they come, so a
count announced and not read takes nothing. Each charge is taken at once if it fits, or
once what is retired and no read can reach is freed; while writes in flight or reads of
retired memory hold memory that will be released, it waits for that memory in the line of
memory as a piece does, until the bound of a piece; otherwise, and at once when the request
could never fit in the memory limit, the request is refused with WriteRejected and Memory and
the connection goes on. Both charges pass to the record of the write with the pieces. Once
the request is registered, and before its write is admitted, the receiver sets aside the
bytes of its reply, with an outcome for each command its updates carry, since a success is
recorded where no charge can be refused. They come out of what the request holds already, or,
when that is less, out of the estimate, so the reply makes no request need more of the
budget; when the budget has no room for that either, the reply takes over the little the request
holds, and that of a delete read in place, which holds nothing, is uncharged. The receiver
computes the rest of the estimate and reserves nothing more: for a single write
PerUnitBytes and PerMemberBytes, and for every write the composite keys and the encoded
length of the commands of each update. The write path reserves it at the
first try of the write, as for a write made on the master, and a refusal goes through the
same resolution and, for a single delete, the reserve for one delete ([write
path](write-path.md#the-refusal)); its end releases it. A write refused for memory has
WriteRejected and Memory as its reply, and the connection goes on. The charge of the pieces
passes to the record of the write (Writes.ForwardedOrigin), which releases it when the write
ends ([the memory budget](storage-and-maintenance.md#the-memory-budget)).

**The time left.** A forwarded write that waits on the master for memory — in the
resolution of a refusal, or deferred behind one — for a place to record the result of a
delete, on a durable master for a place of admission or for the reserve for one delete, for
a piece of its request, or behind a request whose reply is uncharged, waits until half of the
time its call had left when the child took it, counted from the arrival of the first frame of
its request on the operation clock (Writes.ForwardedDeadline). The time left is read from the head of the
request, in its first frame. The deadline is armed only when such a wait begins. When it passes,
the write is withdrawn, not executed, and its reply is Unavailable; the child keeps its
master. The clock is read before each try to prepare the write and before each attempt of a
piece, so memory freed at the instant of the deadline is not taken. A write already
dispatched is not withdrawn.

A request of several frames has to be whole within the time its call had left, the whole of
it, counted from when the master took the first frame. No byte that comes moves this end, and
neither does a pause of the reading, for nobody waits for the call any more once its time is up.
Then the master ends the connection, as after a silence, and drops the request with its charge;
a request that was given up, whose rest the master only reads past, ends in the same way. A
healthy child ends the connection itself first: a send that has not ended when its call is up is a
[lost master](#a-write-through-a-child) to it.

**A pause of the reading.** While a piece waits, or a request waits because an uncharged reply
is owed, the connection reads no frame after it, so the Applied frames and the later requests of
that child wait behind it. The pause lasts from the start of its first wait until the reading
has caught up with the child, so that the next frame has to be waited for: a request whose first
frame arrived in that time counts its arrival from the start of the pause. The system is asked
only whether a receive would return at once, never how many bytes it holds: Windows was seen to
count none while some waited. Under steady pressure the next piece may wait before the reading
has caught up, and a child may send without a gap, so the pause goes on unbroken, and a later
request may be given up, Unavailable, well before half of its own time left. A piece waits no longer than half of the master's own
SlowPeerTimeout from the start of the pause either, whichever comes first.

The same bound holds for a request behind one that is still executed without a charge for its
reply, a single delete at a full budget, whose outcome can take a commit or a whole recovery
of the store. A commit that ends within the bound costs the request nothing. Once the bound
passes, the request is given up as one whose piece did not come: Unavailable and not executed,
a status request too, which its child reports as Unknown. The reading then goes on to what the
child sent behind it, its Applied among it, and each further request is given up without
another wait while the pause lasts. A request whose answer the master holds in memory, a status
request or a repeat whose receipt holds its outcome on a MemoryOnly master, does not wait for
the bound: it takes the slot of the refusal and is answered. An uncharged reply that is recorded
is waited for until the sender has taken it, which depends on how fast the child reads.

A send that makes progress has a new deadline, so a child that sends requests and reads a
trickle would keep a pause, and the memory of its replies, without end. Therefore the master
counts how long both hold at once: its reading pauses, and one of its sends waits for the child
(Replication.ReadingPause, on the operation clock). At any other time the count falls at the
same rate, to zero at the least; neither a new pause nor a send that goes on starts it again.
When it reaches SlowPeerTimeout, the master ends the connection. A child that reads as fast as
the master sends is not ended by it, a loading child included. Short pauses of a child on a link
the stream just fills add up only once both hold for more than half of the time: the count then
rises from one pause to the next and ends that child too. The cost: a child for which both hold
less than half of the time is never ended by this bound, and only the budget limits what it
holds. No share of the budget is kept per connection: one child may hold the free budget until
it is ended, and meanwhile a write of the master that needs memory is refused. The replication
port requires a trusted network (Q101, answered by the owner on 22 December 2026).

The Applied frames of the child are not read during such a wait either. The time of the wait is
therefore left out of the age of the oldest change the child has not confirmed, as it is out of its
silence, so no number of waits in a row ends a healthy child: only the time in which the master
reads counts towards SlowPeerTimeout ([the tail of the children](#the-tail-of-the-children)). So does
not the time in which a lock request, refused for memory, waits until its reply is taken.
`PendingDeliveryByteLimit` holds all the time and alone bounds what is kept meanwhile. The cost: a
child that really is behind keeps its changes that much longer, just when memory is short. They lie
beside the budget, and a child ended in their place would have to load everything again, out of the
same memory.

A piece waits behind those ahead of it in the line of memory, as long as the one at the head
waits, up to that one's bound. During a wait within the bound the connection is watched: what
the child sends meanwhile is received into the room the buffer of the connection has, and the
end of the child's stream or a reset of the connection ends the wait and the connection at once.
A child that has filled that room is there: an end or a reset behind it is found once the reading
goes on, at the bound of the wait at the latest.

### The tail of the children

`Engine/Delivery/DeliveryTail.cs`: one shared tail of the committed transactions, appended
to in the order of the sequences, with one cursor for each child.

**Publication.** A write that has subscribers encodes its transaction under
the writes lock before publishing its stores. Begin knows the full length.
An append fills the current 1 MiB block, moving a transaction that fits a
fresh block to the next block if the current one lacks room. Large
transactions span blocks. If publication fails before delivery commits,
drop the uncommitted blocks and preserve the earlier suffix. The age
starts when the database publishes its position, before index removal
and retirement. Commit publishes complete bytes and links after the
stores, in position order. The sender checks the committed sequence
with an acquire read after the publisher has made the links, payload
and retention decision visible. A forwarded success is recorded before that
append. While a child loads it claims every transaction after
its start position S. There is no copy per child.

**Reclamation.** Before publication the engine reserves room for the
next record, any growth of the maxima ring and the shared timer.
DeliveryHistory stores each transaction's encoded length
and monotonic publication time once in FIFO pages. The oldest entry follows
the least position acknowledged as applied. The sender reads a header
or copies a single frame into its existing connection buffer under the
cursor lock. DeliveryReader keeps the cursor alone.
The publishing thread may take that lock while holding the writes lock to revoke or
advance a cursor. The sender never takes the locks in reverse order. No independent block
reference survives a wait. Once all remaining children confirm a prefix,
its lengths leave the FIFO. Advance any cursor at an exhausted block's
end when the next block appears. Unlink the block and keep at most one
empty spare. Removal clears a cursor's block immediately. The last
removal gives up all blocks, the history metadata and the timer.

**Acknowledgements.** The receiver of a connection checks each Applied when
it arrives, against the one before it (R before the first) and against what
was sent, and gives the tail only the newest of those received together:
before the next request, and whenever the next frame has to be read from
the socket. Each acknowledgement takes the writes lock, so one hold serves
every Applied received together: with 16 writers a hold waits 74 to 93 µs
against 3 to 4 µs with one writer, longer than a child that keeps up takes
to send its next Applied.

**Limits.** PendingDeliveryBytes counts the unconfirmed encoded suffix,
including transaction headers and excluding network frames. Removing a
prefix cannot increase its total less its largest entry. Only the longest
suffix needs checking. DeliveryMaxima keeps candidates in decreasing order
of length. A new entry displaces every smaller or equal candidate at the
back, since the newer entry outlives them. Remove the front candidate
when its sequence is released. Each entry enters and leaves at most once.

At each publication, including every member of a publication group,
revoke the cursors tied at the oldest position while their suffix less
one maximum exceeds PendingDeliveryByteLimit, and every cursor whose own
oldest change is at least SlowPeerTimeout old. Release to the next oldest cursor and check
again. The age of a cursor's oldest change leaves out the time in which the
master did not read that child: the cursor keeps one timestamp from which its
changes count at the earliest, moved on at the end of each such wait. A later
change is never older than an earlier one, so the timestamp holds for the next
change too, once the oldest is confirmed. A single timer watches the change that
comes of age first, even when writes stop; it rests while only children the master
does not read owe a confirmation. A delayed callback rechecks the current entry. Check expiry before
accepting Applied so that late acknowledgement cannot revive a claim.
The sender cannot prolong retention by sending more bytes. Interrupt
evicted connections after releasing the writes lock. No write waits for
a peer. Such a child comes back by [loading again](#loading-again).

**A child that loads** can confirm nothing before it is Ready, and how long that takes depends on
the database and not on the child's health. So from the registration of its capture until its first
Applied no age counts against it (DeliveryCursor.Loading), and the timer does not watch it. The
bytes published since its start position S count all the time, and PendingDeliveryByteLimit alone
bounds them. A child that has died or stands still is ended by the deadline of a send while the roots
are sent, and by its [silence](#a-connection-on-the-master) from LoadEnd on. The first
Applied starts the age of everything it has not confirmed. So a child for which far more than the
default limit was held has to receive and apply all of that within SlowPeerTimeout after it is Ready.

To make a load shorter, look at the build of the indexes first: about four fifths of a load passed
between the end of the data and Ready, 0.43 of 0.56 s with 121,000 entities and 4.3 of 5.4 s with
1,000,000, on a machine with 16 cores.
The first open of a child in a new process takes longer, 2.0 s for 0.54 s in a process that has
opened one before, with 121,000 entities. The likely cause is code of the load that is not compiled and
optimized yet. Shipping it compiled ahead of time is a possible later step and is not built.

**The claims of lost children.** A child whose connection ended otherwise than in order may
come back ([a connection on the master](#a-connection-on-the-master)). Its cursor stays in
the group without a block and without a connection to interrupt, at the last change the child
confirmed, and holds the changes after it as any child does, within the same two limits. Its
age is that of the oldest change it lacks, as long as it lacks one: when a write comes after
the loss, the claim ends SlowPeerTimeout after that write. A claim that lacks nothing ends
SlowPeerTimeout after its loss, so that a master nobody writes to does not keep it for
good. For a child lost between LoadEnd and its first Applied the age counts from the loss. The
claim is made and the child taken out of the group in one hold of the lock of the
writes: no write is published between the two.

A claim belongs to the instance that left it, which says its number in its Hello. An
instance has at most one: a later one takes the place of an earlier one.

A child that comes back is placed at the change after its own position
(DeliveryTail.Resume). It may have applied more than it had confirmed, so its position is
at or above its claim, which it takes back with its age. Without a claim a child can
still go on when the tail holds the change after its position for another child, or when it
has applied everything published. What it lacks then counts from its return: a change held
only for a child the master does not read can be older than SlowPeerTimeout, and the child
would be ended as soon as it is back, again and again.

**Physical capacity.** Count managed backing outside instance admission.
For block size B = 1,048,576, P pending bytes and W the full length of
an in-progress append, allow at most
`2 × ceil((P + W) / (B − 3)) + 3` block arrays. Allow a partly released
first block, a final block and one spare. For the others, pair each block
closed below half full with its successor. Such a block was left to
start a transaction that could fit a fresh block but not the remaining
space. The pair holds more than B bytes unless a final UTF-8 character
requests four bytes with one to three bytes left. Then the successor
alone holds at least B − 3. Pairs are disjoint. Every unpaired completed
block is at least half full. A network wait adds no block.

For a byte limit L, each change takes at least 21 bytes. There are at most
`1 + floor(L / 21)` pending records plus one during publication. Each
page holds 256 pairs of 64-bit values. Allow a partially occupied page
at each end, and at most one empty page after drain. A ring of pairs
of length and sequence starts at four and doubles when full. After
excluding one largest entry, k distinct positive lengths take at least
`k × (k + 1) / 2` bytes of L. Allow one new candidate during append and
both the old and new ring during growth. Count each array with its runtime
header. The memory budget still covers connection buffers and write
preparation.

### A write through a child

`Engine/Child/Forwarding/Forwarder.cs`: each write of a child is forwarded to its master
over the one connection of the child, and the call returns once the master has executed it
and this child has applied it.

End to end, across the two nodes:

1. The set of the child (Sets.SetOperations) calls WriteAsync, which checks the write,
   encodes its request and queues it (steps 1 to 3 of a call, below).
2. The sender of the child's connection (ChildSender) registers the call (PendingRequests)
   and sends the frames of the request (Child.MasterLink).
3. On the master, the receiver of the connection (Children.ChildConnection,
   Children.RequestReceiver) puts the request together
   (Replication.Forwarding.MessageAssembler), checks it and its root
   (Replication.Load.BlockImport) and submits it to the write path
   (Writes.WriteCoordinator.Forward).
4. The write path prepares it, placing the root it brought (Writes.WriteExecutor), and
   publishes it as any write of the master; its reply is recorded for the connection
   (Delivery.RecordedReplies) before its transaction is appended to the tail of the
   children.
5. The sender of that connection sends the reply, then the transaction.
6. The child follower assembles and validates the reply (ReplyReceiver).
   PendingRequests decides the outcome. The follower applies the
   transaction in stream order (Loading.ReceivedChanges).
7. WriteAsync waits for the child's clock to cover the write position, and returns it.

These steps describe a new write. A retained commit has no new
transaction. Only a reply identified as a replay can carry a position
already reached by the child. Validate the operation ID as well as the
transport correlation. A status request has its own reply and proves no
local application. See the [retry protocol](operation-retry-protocol.md#memoryonly).

A call, in its order:

1. The checks that need no master. The set has checked the arguments and validated the
   entity against the schema, before it calls. A token cancelled already ends the call. A
   write carries no position: the master is never behind a position it issued ([session
   consistency](../decisions/session-consistency.md#no-session-object-amended-on-18-december-2026)).
2. The request (Replication.Forwarding.ForwardEncoding): the operation ID (32 bytes) and
   the time left (8 bytes), then the body. The head of a write is its kind (1 byte), its
   entity type id (UInt32) and its expectation: a mark, 0 for none, 1 for a revision
   followed by its two UInt64 values, 2 for an `Int64` version followed by it. The key
   follows, and for an insert, a replace or an upsert the root length (UInt64) and the root
   of the entity in the load format, which the root writer writes without the arena of the
   child ([writing a root](arena-protocol.md#writing-a-root)). A status lookup is kind 6.
   At take the sender adds the time the call has left under `SlowPeerTimeout`, a duration;
   a master that has to wait for memory or for a slot to record the outcome ends that
   wait at half of it with `Unavailable`, not executed. The child reserves the estimate
   of the write before it encodes the request, and the request once it is encoded. A
   single delete is never refused for the memory of the child: when the budget refuses
   either, a delete whose request is one frame takes the reserve for one delete that the
   child keeps in its headroom, the estimate of one write and the payload of one frame
   (Child.Forwarding.DeleteReserve). One delete holds it, from those reservations until
   its request is released; another waits for it until `SlowPeerTimeout` has passed since
   its call, on the clock of delivery, then ends `Unavailable`, not executed; it ends by its
   token too, and at once when the child closes or loses its master, as a call decided then
   ends. A delete whose request takes more than one frame, a key of about 64 KB or
   longer, is outside that guarantee ([Q70, bounded to one
   frame](../decisions/write-admission.md)): on a full child it is refused with
   WriteRejected and Memory, saying so, and on a full master it waits as a piece and ends
   `Unavailable` at its bound. A delete that waited keeps that one deadline through the
   queue: it is queued with the time of its call, so its wait counts in the time it has left at take,
   and the queue ends it at that deadline even behind older calls. The reserve does not
   cover the application of the delete: the call waits for it as for any write (step 4).
3. Admission to the sender's queue (ChildSender). The child looks up the sender before
   encoding the request. After reserving the request, it registers for cancellation
   outside the queue lock. A callback that runs before admission finds no queued call.
   Under the lock the sender checks the connection, the lifecycle and the token again.
   A refusal leaves no registration and follows the precedence at the call.

   PendingRequests keeps one list in admission order. Taken calls
   precede queued ones. A dictionary matches unanswered calls by id,
   so even an out-of-order answer removes only its own entry. An
   answered call still being sent keeps its place in deadline order.
   The same lock orders withdrawal, expiry, take and shutdown. A queued
   call can be unlinked directly even behind a blocked send. Removal
   unregisters without waiting and detaches the callback from the call.
   At take the sender checks the token itself, so delayed notification
   cannot let a cancelled write through. After take cancellation no longer
   withdraws the call. A completed caller holds no encoded request. A refusal before
   admission returns every reservation. After it the estimate and the input of a batch
   return at the reply, and the encoded request once the sender no longer owns it.
4. The reply. A refusal of the master is thrown as the master gave it.
   Wait for local application through the position of the write, within
   the database's `SynchronizationTimeout`. The first reply precedes the
   transaction on the wire, though the follower may already have applied it
   when the caller resumes.

A write batch is one call (WriteBatchAsync): its request carries its members in their
order, each with the root the batch of the core encoded when it was added, after the head
that carries the operation ID and the time left
(Replication.Forwarding.ForwardEncoding); the rest of the call is that of one write. The
child applies the transaction of the batch at its one position (Loading.ReceivedChanges),
so once its clock has that position every member is visible, and it acknowledges no part
of it.

On a unique violation the master identifies the index and, for a
batch, the operation. There is no separate reply field for the key.
The child validates both identifiers against the request, even
when a timeout or cancellation can still settle the call.
It keeps an attempted key only where a write can claim a unique value.
Only the winner of the terminal decision may use that key for the
exception, and it clears the call's reference before completion.
The sender's ownership of the body is independent.

The wait for the application ends otherwise: at the timeout, or at once when the child
faulted or closed, in SynchronizationTimeout with the committed position,
since the write is committed and must not be repeated, and an application retries on
Unavailable. The message distinguishes expiry from close and fault using the
cause that ended the wait, even if the state changes before delivery. The loss of the master
does not end this wait: a child that comes back within the timeout applies the write, and the
call succeeds.

**The forwarding deadline.** Every call gets one interval of the child's
`SlowPeerTimeout` from admission through validation of a complete reply.
The whole batch shares it. Neither progress nor unrelated traffic renews it.
Expiry is inclusive. Queue order is deadline order because all calls have
the same allowance, but for a delete that waited for the reserve: its
interval runs from its call (step 2 of a call), so its deadline can come
before that of the oldest call. One timer wakes the connection for the
earliest deadline.
The timer can run late, so the sender checks again at take, on every
socket send attempt and at send completion. An expired queued call leaves
with `Unavailable` unless a higher-priority condition decides it. Expiry
after take ends the link. Further sends stop, even retries after a short
send. Ending the link also interrupts the follower's waits for capacity
and permission to apply.

**The send deadline.** Every send of a child that has its load, including a lock
request or a standalone Applied, has the child's `SlowPeerTimeout` from the start of each part
the socket is given, so each part the socket takes starts it again. When
it passes, the link ends with `ConnectionLost`, or `WriteTimeout` when a
taken call has expired too. A call admitted before the part began expires
no later, so the part arms no timer of its own while such a call heads the
list. A child with nothing to send waits for no send deadline. Its sender wakes
for the next [heartbeat](#a-connection-on-the-master).

**Delivery evidence.** Admitting a send that includes the final byte makes
delivery possible. Only a short count returned before the terminal decision
can restore proof of incompleteness. Failure of the socket operation alone
proves nothing. The child validates a reply outside the sender lock and
decides under it against that call's own deadline. A timely refusal stands
even if sending the remaining bytes stalls. The request remains charged
while the sender owns it. Its deadline retires once both send and reply
have settled. The caller can receive a terminal decision before a socket
completion releases the buffers. When the reply comes first, the sender
releases the request when its send ends and before it sends anything
else; otherwise the reply releases it. The master sends a write's reply
before its transaction, so the child's `Applied` of that transaction
always follows the release.

**The lock of the calls.** The lock of PendingRequests may take the lock of
the memory budget inside it: a request released under it returns its bytes,
which may wake a waiter of the budget. The budget never calls back under its
own lock, so the order is never reversed. Outcomes are published and the
link is cancelled outside the lock of the calls. Only the sender releases
the request it is sending, even if a deadline ends the caller first.

**Loss, close and expiry.** For each unanswered call, proof the master could
not execute it gives `Unavailable`. Otherwise the result is
`IndeterminateOutcome`. Nothing is replayed. A confirmed answer stands.
The separate wait for local application starts after a confirmed commit.
A call belongs to the connection whose sender it found at its start, also while it
encodes its request or waits for the reserve: a child that has come back meanwhile never
sends it over the new one.

### Following the master

`Engine/Child/Following/Follower.cs`: how a child receives the transactions after
`LoadEnd`, applies them and tells the master what it has applied.

**Before Ready (CatchUpAsync).** The sender of the child starts first, for the signs of life the
master waits for from LoadEnd on. The transactions of (S, R] are applied in their order, each
received within OpenTimeout, as every part of a load is: the open of the child waits for
them. At R, ReceivedChanges checks that committed Deletes resolved all missing update
targets and checks the unique indexes. Then the child becomes Ready at R. Before R the
mixed state of the copy and the stream is private to the load, so nothing has been
acknowledged. A load that ends in between ends the sender and waits for it, and only then
gives back the buffers and the connection the sender uses (AbandonAsync).

**After Ready (FollowAsync).** The child acknowledges R, then applies every transaction as it
comes and, whenever no more of the stream has arrived whole and it is about to read more,
acknowledges the last one it applied (Applied(sequence), once for each burst it received,
within a transaction of several frames as well; ApplyNextAsync). So under a stream that never
pauses it still sends an Applied at least once for each fill of its receive buffer. An Applied
sent only at the end of a transaction would wait as long as each transaction ended with a
whole frame of the next one already received. The follower does not send the Applied
itself: one task sends on the connection, the sender of the child (Forwarding.ChildSender),
which also sends lock requests and forwarded writes. The follower publishes its applied
sequence to it and wakes it, and the sender sends the newest one.
Reads go on meanwhile: they are protected by epochs, as on a master, and never wait for an
application. Retired memory is freed by the applying thread (ReceivedChanges.Publish).

**Lock replies.** Only the endpoint of the original connection can deliver
a reply. After a grant the caller waits for local application of its position
and checks ownership again. The follower continues receiving transactions
while that caller waits. An unconfirmed release or cancellation retires
the link, including all other grants and waiters on it.

**Write replies.** The master answers a write the child forwarded with a WriteReply, which may come
anywhere in its stream, also between the frames of a transaction; the follower hands each
frame to `Forwarding.ReplyReceiver`. Once a complete answer is validated,
`PendingRequests` decides whether it is timely. The follower reads a reply of one frame
in the charged receive buffer before the next receive. For a reply of several frames it
charges each piece to the child. If a piece does not fit, the follower keeps the earlier
pieces and pauses at that frame under the capacity rule below. The pieces are released
after decoding or when the connection ends. A reply before Ready or an announced length
beyond what a `ReadOnlySequence<byte>` can represent is invalid. The follower treats an
invalid reply as an invalid frame of the master.

**What a transaction has to be.** Its sequence follows the one before; it is checked by its
frames and its announced length (TransactionAssembler). A Write carries a root stamped
with the transaction sequence. A Delete names a key, an Update carries the effective
commands for its predecessor, and Unchanged advances only the position. An invalid
transaction is refused whole. Before Ready this fails the open with Unavailable. After
Ready a malformed stream ends following at the prior position. A fully checked Update that
contradicts the live predecessor faults the child at that position.

**Assembly.** The child puts the transactions together from their Transaction frames, one
at a time (TransactionAssembler), and checks each frame before any of it is used. While
no transaction is in progress, a frame begins one: the sequence that comes next, the
length of its effects, at least one byte, no more effects than that length can carry and
no more bytes than it announces. While one is in progress, a frame holds only its next
bytes, no more than it still announces. A frame carries EndsABody exactly when it
completes the transaction, and each failure is ValidationFailed. Whether the effects are
valid, and as many as stated, is checked when they are applied. A transaction of one frame
is handed out where it lies, in the payload of its frame, and is valid until the next
frame is received. One of several frames is collected in a TransferBuffer charged to the
child. The pieces stay with the connection, charged to the child, whether transactions arrive
back to back or the stream pauses between them, so that the next transaction of several
frames reuses them. The child gives back every piece that no transaction holds when it needs
the memory: before the follower waits for memory (Capacity, below), and before a write, a
lookup or a lock request of the child is refused for memory, which then tries once more.
The assembler guards its pieces with a lock of its own for that, held for work in memory
only. The end of the connection releases them all. The
pieces a frame needs are taken before any of its bytes is accepted, and the state of the
assembly changes only after them, so a frame the budget cannot hold, or a transaction
announced larger than the limit of the child, is refused with the limit that refused it
and changes nothing: the follower keeps the frame and tries it again (Capacity, below).

**Capacity.** Before Ready, a controlled refusal to hold a frame or apply a transaction fails
the open with Unavailable. Once Ready, the follower keeps the refused frame or complete
transaction on the live connection and pauses at it: it marks itself as the waiter of the
budget and tries once more, and refused again it waits until memory is freed after that
mark, or at most the retry pause, and tries again (MemoryBudget.BeginRetry,
WhenFreedAfter). Memory freed before the mark is seen by the attempt that follows it;
memory freed after it wakes the wait. The attempt's own rollback does not. It holds no
writes lock while it waits. Reads continue at the applied position and no later frame or
acknowledgement passes the blocked work. Closing ends the wait, and closing or an observed
connection end releases the backing.

**Stopping.** A child that stops following — a frame that is not valid, a connection that
ended, the end of the master's stream, the frame Closed, a send of the sender that failed,
the close of the child — ends its connection. A Ready child continues serving reads at the
last applied position. A faulted or closed child refuses reads. Nothing of a transaction
it was putting together is applied. The writes of the child find no sender from then on, so
new writes report `Unavailable`, and a wait for a position goes on until its own end. The
[forwarding rules](#a-write-through-a-child) decide outstanding calls separately. The follower
releases the receive assembler after its last use. Its task ends after everything of the
connection has: the sender, the receiver, the calls and the application of what was received.
Then the child [comes back](#coming-back).

**The frame Closed.** A master that closes in order or is faulted sends it after every write reply it owes and
every transaction of its tail. Every write not answered before it was not executed and
will not be (Children.ChildConnection). The child samples time once.
For each unanswered write whose deadline has yet to pass, `Closed`
proves non-execution. A late frame cannot resolve an uncertain outcome.
The end of the connection invalidates its lock handles and pending acquisitions.
The child stops following and reads no further frame. A nonzero correlation id,
a body or an unfinished transaction or reply invalidates `Closed`.
A `Closed` before Ready fails the open.

**Suspension.** A test holds back the application with Suspend
(EngineDatabase.SuspendApplying): a transaction that is complete waits, before it is
applied, until no suspension is left (Suspensions), over every connection the child makes. The
lock that guards them is taken alone, for a few instructions.

**Waiting.** Before Ready, OpenTimeout bounds each wait of the load and of the catch-up for the
next byte, on the clock of the open; the open fails saying that no byte was read for it.
Before its HelloReply a child accepts the frame `Waiting`, empty, with no flags and
no correlation id: no turn to load has come yet, and its OpenTimeout starts again. After one,
an open that times out says that no turn freed, names `ConcurrentChildLoadLimit` and points
to the replication guide. A `Waiting` after the HelloReply is a malformed frame.
After Ready, `PeerSilenceTimeout` bounds each wait for the next byte.
A whole buffered frame needs no wait. Time counts only while the child
waits for bytes (Replication.ReadProgress), and each byte read starts the
interval again, a part of a frame too.
The wait ends before local application, suspension or a pause for capacity.
No receive traffic extends the separate deadline for a forwarded write.

The timer reads the clock: a stale or early notification arms it again for
what is left of the current wait. At the timeout it cancels the posted
receive, and the reader decides when that receive ends: bytes it returned,
or bytes waiting in the system, are an arrival and the child reads on;
an end or a reset waiting there ends the link for its own reason;
otherwise the master is lost. Expiry is inclusive. A starved child thus runs
past its deadline by the delay of its own continuation, and only while bytes
keep arriving. Bytes read at the deadline are an arrival, so a malformed
frame ends the link for its own reason; neither outcome confirms a
forwarded write. The reader's decision of expiry stops sender take and socket
admission under the pending request lock and freezes delivery evidence
before publishing `MasterTimeout`.
Already admitted sends can still arrive. The sender checks its own
deadline and does not poll the receive clock. Call completion and
cancellation of I/O run outside the lock. The first loss reason survives
teardown. Local fault and close keep their lifecycle precedence.

.NET reports a cancellation that meets the begin of a socket operation as an
abort by the system, on Windows above all. Both nodes count it as a
cancellation (Replication.SocketAbort), for every receive and send of a
connection and for the connect of a child: an open does not name the end of
its own time as the failure of an attempt. A send that its token ended may
still have left whole, so a write whose last frame it carried has an unknown
outcome.

A reset is a failure and ends the connection, and so is an abort of a send that
no token asked for. A receive that ends by such an abort is asked for once more,
with its token and within what is left of its time: on Windows a receive can be
aborted although nobody asked for it, on a connection that is healthy. It is seen
where the token of the receive before it was cancelled when that one had just
completed. As far as the source of .NET shows, the abort comes from below it; who
errs is not proven. A second abort of the same receive, with no byte received
between the two, ends the connection. That holds as well while a child waits for
its turn or for memory, however long it waits: the child sends nothing then, and
the master watches it by one receive for the whole of such a wait
(ChildConnection.WatchAsync). The abort nobody asked for was seen only on the
receive right after one whose token was cancelled, so at most once in a wait.

The sender handles
forwarded writes and acknowledgments. Ending either loop interrupts
the other, including waits for permission to apply or for capacity.
Resuming releases a suspension. Freeing memory or reaching the next
retry also ends a wait for capacity.
Every application passes the barrier of the close (ReceivedChanges.Apply), so that a close
frees the arena only once no application is in progress; one after the close is refused,
and the child stops.

### Reaching the master

`Engine/Child/MasterConnector.cs`: one attempt connects to MasterUri, sends the Hello and
waits for the answer. An attempt has OpenTimeout for all of it, and a `Waiting` starts that
time again. The clock is that of delivery.

- **At an open** the attempts follow one another until OpenTimeout has passed. A master that
  cannot be reached is tried again after a pause; an answer decides the open, a refusal fails
  it at once. The `Unavailable` of an open that got no connection to its master, or none that
  lasted until an answer, has the last failure of an attempt as its inner exception and names it
  in its text, also after a `Waiting`. If no attempt had failed when the time ran out, the text
  says so.
- **A child that has been Ready** makes one attempt at a time and never gives up. An attempt
  that gets no valid answer changes nothing of the database. One that gets the first frame of a load
  [replaces it](#loading-again). The failure of the last attempt, or of the load it led to, is kept until
  the child is back or a master answers with a refusal, for which the status has a reason
  (`FollowingLoop.AttemptFailure`). Meanwhile it is the inner exception of the `Unavailable` of a write
  or a lock request that finds no master.

The pauses begin at `ShortestReconnectPause`, double after each attempt and stop growing at
`LongestReconnectPause` (Replication.RetryPause). They have no random part: a master takes a
child that comes back without a turn, and a few children of one master need no spreading.

### Coming back

`Engine/Child/Following/FollowingLoop.cs`: how a child stays with its master. One task runs
one Follower for each connection, one after the other, and between two of them the attempts
to come back.

**When.** The attempts of a child go up one ladder: at once, after `ShortestReconnectPause`,
then after pauses that double up to `LongestReconnectPause`. Each loss and each failed attempt
takes the next step. So the first loss after a load is followed by an attempt at once, and a
second one a moment after the return by an attempt after the shortest pause. The ladder begins
again only after a connection that stood for at least `LongestReconnectPause` and over which
the child had caught up: a master that accepts the child and loses it each time would otherwise
be asked without a pause for good. The time is that of the pauses, looked at when the connection
has ended. The attempts end when the child closes, at once, or is faulted, at the end of the
pause. An answer of the master moves the child on the ladder too:

- It says that only a load helps: the child asks for one at once, since the master is there and
  gives the children that load their turns.
- It refuses the child, `MasterRefused` or `SchemaChanged`: every pause is the longest from
  then on. What the master said does not mend itself, but it can be opened again, or the
  address may lead to another one.

**What the child sends** is the database, the history, the schema and the position it has
applied, with the number of its instance. The master goes on from there or refuses, and the
child takes S and R from the LoadEnd of the answer and follows from S. The master compares the
name and the schema first, then the database, the history and the position, so a child that a
load cannot help learns that and not that it needs one. After every refusal but
`ReloadRequired` the child sends the same again: when the master it had is back, it goes on
without a load. After `ReloadRequired`, and once it has no database, it sends its name and its
schema only, and gets a load.

**The order.** The next attempt begins after the task of the last follower, so nothing of the
old connection runs beside the new one. Before anything of the new connection is published,
the clock takes the leaderships of the master. If they changed, every wait for a position is
decided again with them: a wait for a write that a failover lost ends with `HistoryMismatch`, or
at its deadline when the leadership of that write is not among them, and never succeeds because
another leadership reaches the same sequence. The locks and the writes go to the new connection
next, and only then the state of the child says Connected.

**What outlives a connection** is the load of the child with its indexes, the clock with
its waits, the reserve for one delete, the locks object and the forwarder. The queue of
requests with the lock connection, the sender, the receiver of replies and the assembler are
made for each connection (Follower), so a grant, a reply or a request of an old one cannot
reach the next.

**The state of the child.** From the loss until it is back, or until a new load begins, it is
Ready and Disconnected. The reason is how the connection ended or, once a master refused it,
that answer: `MasterRefused`, `SchemaChanged` or `ReloadRequired`. A later attempt that reaches
nobody leaves the reason as it is. The first two end when a master accepts the child, and the
third when the load begins.

**Memory.** An attempt charges the buffers of its connection (196,800 bytes) and gives them
back when it fails. The line of leaderships is charged to the headroom by its length, at most
1,000 of them and about 16 KB. When it changes only the difference is reserved or released; a
child without memory for either has made a failed attempt.

### Loading again

`Engine/EngineDatabase.Reload.cs`: a child loads the database again in the same instance, on
the task of its following, over a connection on which it said that it holds nothing.

**Two lifetimes.** What an instance is made of falls into two parts. The data of one load is
one object (`DatabaseParts`): the arena, the roots, the tables with their indexes, the
protection of reads, the retired memory, the clock and a budget of its own. The rest belongs to
the instance (`OpenInstance`): the sets, the locks, the forwarder, the lock of the writes, the
budget the load charges and [the seed of the hashes](arena-protocol.md#the-comparison-of-a-key).
A set holds the table of its load and is given that of the next one. An index handle looks its
index up when a search begins. So whatever an application holds stays usable, and no read costs
more for it. What is computed from the data of one load does not enter the next:

| Kept over a reload | After it | Why |
| --- | --- | --- |
| A set, an index handle, the locks object, the schema | The same object, with the new data | It belongs to the instance |
| A search or an enumeration that has not begun | Runs in the new load | It takes the table when it begins |
| One that has begun | `Unavailable` at its next step | Its place is in the old load |
| The key of a read that waits | Finds its entity | Its hash is made with the seed of the instance, not of a load |
| A write batch, an update, a record | Is written as one made after the reload | It holds values; its keys are made when it is submitted |
| A revision, a version | Matches the state it was read from, and no other | It names the history, the sequence and the leadership ([write path](write-path.md#what-the-executor-does)) |
| A position | Is reached, or ends its wait with `HistoryMismatch`; with `SynchronizationTimeout` when the new load does not know its leadership | It names the history and the leadership, which the new load brings with it |
| An operation ID | Finds its write; in another history the write ends with `HistoryMismatch` and is not executed | It names the history |
| A lock | Is lost | It ended with its connection, before the reload |

A load that has ended keeps nothing alive but what an application holds of it, and its tables let go
of the data (`EntityTable.LetGo`). They let go of its clock too: each clock leads to the next one, so
one that stays would keep that of every load a child tries.

**The order.**

1. The child connects as one that holds nothing and reads the first frame of the load. Until
   then it serves what it has: a master that refuses it, makes it wait for its turn or
   goes away takes nothing from it.
2. It remembers the last position it showed (`EngineDatabase.LastVisible`), sets the mark
   `Reloading` in [the word of the lifecycle](#the-lifecycle-of-an-instance) and is `Loading`.
   No read and no write begins from here on, and the waits for a position go on with the clock
   of the new load ([write path](write-path.md#waiting-for-a-published-position)).
3. The worker of the maintenance ends, since the child is not Ready. The reads inside the old
   load leave, and its protection takes every slot for good
   ([the end of a load](arena-protocol.md#the-end-of-a-load)).
4. Under the lock of the writes the old arena is freed, and the budget of that load gives back
   everything it still charged. Only now is anything of the new load made.
5. The new load comes as at an open: roots, then the transactions of (S, R].
6. The sets get the new tables, the locks and the writes the new connection, and the child is
   Ready. That clears the mark. The reads that waited begin, and then each wait for a position
   that the new load has reached ends.

**A failure** ends the attempt and frees what it had made. Before step 2 the child is Ready as
before. After it the child holds nothing, is `Connecting` for the reason its load ended, and
begins again at step 1 after the next pause of the ladder. The mark stays from the first of these attempts to Ready: all of
them are one reload.

**A failure of its own.** The connection, the memory and the answer of a master explain most
failures. What none of them explains is `ReloadFailed`: a frame that is not valid, a load that
ends below the last position shown, an exception of the child itself. Such a failure comes back
with every load, so nothing else would tell of it. The exception is kept for as long as the reason
(`FollowingLoop.LoadFailure`) and goes with the `Unavailable` of each read that is refused. The child
goes on trying and is not `Faulted`: the next master may send a load that it can take.

**Why it is not back.** A child without data has one reason at a time, and an exact one is not
replaced by one that says less. `FollowingLoop.Explain` alone changes it:

| Reason | Comes with | Stays over | Goes with |
| --- | --- | --- | --- |
| `ConnectionLost`, `MasterTimeout`, `MasterClosed`, `Unknown` | The end of an attempt or of a load, when none of the reasons below stands | Nothing | Every later reason, or the next load |
| `MasterRefused`, `SchemaChanged` | The answer of a master | Attempts that reach nobody | The answer of a master that accepts the child or refuses it for another reason |
| `ReloadFailed` | A load that failed by itself, with its exception | The next loads, loads lost with their connection, attempts that reach nobody | A refusal, a load refused memory, Ready. A later failure of its own replaces the exception |
| `Memory` | A load refused memory | Nothing, but for a child that is `Faulted` by it | Every later reason, or the next load |

The status adds one that is not kept: `ViewCallback`, while a view is inside the old load. It comes
before the others. While the child is `Loading` or `CatchingUp`, the status shows `ReloadFailed` and
none of the others. A child without data that waits for its turn to load at the master keeps the
reason it had until the master accepts it.

**The reads that wait** do so on the threads of their callers and hold nothing of the database
(`Lifecycle.ReloadWaits`). `ReloadReadTimeout` is the time of the reload and not of a read: it counts
from step 2 to Ready, over the wait for a view callback and over every load that fails. When it is
up, the reads that wait and those that come later end with `Unavailable`. With a time for each read,
every new read would take one more thread for as long as the load lasts, whatever the value. Each
read ends its own wait by the clock. A timer would need a thread of the pool, and the reads can hold
all of them where the pool has a largest size: nothing would then end them, and the load, which needs
threads too, would never come. A read whose reload ended in time is answered, however late its thread
goes on.

**The status of a write** is `Unknown` until the new load is served, for an ID of any history. The
history of a load that is under way decides nothing yet: that load can be lost, and the child then
come back to the master it had.

**A position never goes back within one leadership.** A load that ends below the last position
shown, in the same history and under the same leadership, is not what it claims to be, and the
child does not take it. Under another leadership or in another history the position can be
lower, and a read that depends on no position returns the state of the new master.

**Another schema.** An instance has one schema for its life. A child whose master has another
one keeps its data and says `SchemaChanged`. It learns this from the answer to its Hello, so
the child never gives up its old data for a load it could not take. When the master changes while
the child already holds nothing, it is `Connecting` with that reason until a master has its schema
again.

**Memory.** Within a load, a root, a growth or a change that is refused memory frees what
waits for its release and is tried once more. Refused again, that load has failed. The child
then holds nothing at all, which gives the next load more room than this one had, so it
tries once more. A second load refused before the child was Ready makes it `Faulted` with the
reason `Memory`: under unchanged conditions a third would end the same way. An allocation the
system refuses ends its load at once and counts the same. A connection lost in between does not
begin the count anew.

**The status** during all this is `Loading`, then `CatchingUp`, with the connection
`Connected`, and `Connecting` between two attempts.

**A close** ends the attempt wherever it stands and then frees the load the instance has, if
any. A view callback keeps the close waiting as at any other time.

### Applying what a child receives

`Engine/Child/Loading/ReceivedChanges.cs` applies the roots of a load and the effects of
the transactions of the stream by the one rule above.

The child addresses an entity by the key in the root, never by a slot of the master, so a
key copied twice in a load, from two slots, a key the capture copied after a write the
stream carries, and a slot the master gave to another key, are all resolved by the rule.
Why the rule ends every key at its state at the readiness position R, given that every
copy is applied before every transaction after the capture start S, and that a copy is a
state of its key between S and R:

- A key no transaction of (S, R] touches has its state of S in every copy of it, or no
  copy when it held none.
- A key one touches ends with the state of the last of them, which the rule applies or
  finds already held, since no copy is later than R.
- A delete removes what it finds older than itself, and no copy can come after it to bring
  the key back.

So the capture needs no mark of a deletion and no slot kept from reuse.

**How.** Under the lock of the writes, as a write on a master is: each change is checked and
prepared first — the root placed in prepared blocks for the lifetime it goes to —, then
what the publication of all of them needs is reserved together
(Entities.ChangePublisher.TryReserve): the nodes of the secondary indexes they change,
each index once, room in the primary index for each insert and a place in the retired list
for each replace or delete. The publisher keeps none of the secondary indexes during the
load and the catch-up; the child builds them once before it is Ready ([ordered
index](ordered-index.md#the-build-after-a-load)), and from then on the publisher keeps them,
as on a master. Nothing is published until every change of the transaction is prepared and reserved (Publish); a change that is
not valid, a reservation that is refused, and an arena that refuses a root give back every
change prepared since (GiveBack), so a transaction is applied whole or not at all. Then
everything prepared is published at once by the publisher of the write path
(Entities.ChangePublisher), with the sequence of the master as its stamp, so the revision
of every entity on the child is its revision on the master. The key of a root is read from
the checked bytes before anything is taken for it (Replication.Load.BlockImport), so a
skipped state takes nothing of the arena, the root table, the index or the retired list;
for a String key its text is decoded into a string first, the one allocation a skipped
state makes beside a growth of the set of the keys a transaction names. A replaced root is
placed for the lifetime of the entity it replaces.

**Each key once.** A transaction names each key once: two changes of one key would be prepared
against the same state. The keys its effects name, prepared or skipped, are one set of
(table, key) by the comparison of the entity type (TransactionKeys), as the keys of a
batch are on the master, so the check costs one look into the set for each effect. The
list of the prepared changes and that set serve every transaction, charged to the budget
of the child by their arrays when they grow ([the memory
budget](storage-and-maintenance.md#the-memory-budget)); after a published one that named
more keys than ChangePublisher.KeptRoom both are let go, so a child does not keep the room
of the largest transaction it applied, while an attempt that was refused keeps the room it
grew for the next.

**Publication.** A transaction at sequence s is published in the three steps of every
publication: each change makes its stores before the position, the position of the child
becomes s once, then each change makes its stores after it, so a read never returns a
state at a position at which the master did not have it ([write
path](write-path.md#how-a-publication-is-made)). A root of the load is published without a
position: the end of the load publishes the capture start (EndLoad). Once the first step
has begun nothing can fail: every store goes to what the preparation took and reserved,
and nothing allocates. Should one fail anyway, a defect, the instance is marked faulted
at once, under the lock, in its lifecycle word (Lifecycle.InstanceLifecycle.TryFault, one
interlocked operation), so that reads, writes and the state see it together and a read
that backs off on a mark gives up with Unavailable instead of waiting for a stamp that
will never come, as on a master; once it has left the lock it runs the rest of the fault,
the wake of the waits for a position (the action given to the constructor; EngineDatabase,
the order of the locks, and [the lifecycle of an instance](#the-lifecycle-of-an-instance)).

**Unique indexes.** During the load and the catch-up no index is kept and nothing is
checked: copied roots may reflect different published positions ([replication and
hosting](../decisions/replication-and-hosting.md)), so two of them may hold one value of a
unique index for a while. At the position the child becomes ready at, before it is ready,
the indexes are built, each unique index is walked once, and a value held twice is a
protocol failure that fails the open (BuildIndexes).
From then on a transaction received is checked on the state it leaves, as the master
checks the changes of one write (Entities.ChangePublisher.TryReserve): its changes may
exchange values or take one another of them frees, and one that would give a value a
second owner gives back what the transaction prepared and stops the child as a protocol
failure does, before anything of it is published, and nothing is repaired: the master
cannot have sent it, so the stream contradicts what the child holds.

**Memory.** A root or a transaction the arena refuses follows the rule of a write refused for
memory: what is retired is freed and it is tried once more, each try and each drain in a
hold of the lock of its own (TryPlace, TryApply), and the wait for the reads outside it.
Between those holds nothing takes memory of the arena: during the load no other thread
takes the lock, since the members that take it refuse a child that is not Ready and the
close takes it only after the barrier, and later only a drain or a count of the counters
can. A try that prepares everything tops the standing reserves of the indexes up before it
publishes, and the last try before a refusal is made after every index gave back what it
holds above the bound of the changes waiting, with no top-up, so that the reserves are
never the reason of a refusal ([ordered index](ordered-index.md#the-reservation), "The
standing reserve"); a reservation that is refused takes nothing, and what the transaction
prepared is given back (GiveBack). For a root of the load the second try is the last:
before the child is Ready no read can hold retired memory, so there is nothing else to
wait for, and a root refused again cannot be held: the open of the child ends with
Unavailable and the reason. A transaction refused again waits for the reads that hold
retired memory, what they held is freed, and it is tried a last time; refused then, it
cannot be held: Apply ends with Unavailable, which fails the open of a child that is not
Ready yet. A Ready child tries a transaction once for each call instead, and returns the
limit that refused it, after it gave back what the attempt prepared; its follower pauses
and tries it again when memory is freed (Following.Follower). A retry first frees what is
retired and gives back the reserves of the indexes.

**The estimate of a transaction.** A transaction is a write unit: each attempt reserves
PerUnitBytes, the base of a write unit, and PerMemberBytes for each effect before it
prepares the first, and releases it once the attempt ends, published or given back ([the
memory budget](storage-and-maintenance.md#the-memory-budget)). The number of the effects
is the one the header of the transaction states
(Replication.Transactions.TransactionFormat), so nothing is read twice; the attempt checks
it against the effects it reads, and a transaction whose number disagrees is malformed. An
estimate the budget cannot hold refuses the attempt as the arena does, so a Ready child
pauses at the transaction with the same wait.

## The lifecycle of an instance

The state of an instance is one word that the database owns
(`Engine/Lifecycle/InstanceLifecycle`), and every place that decides an outcome reads it: the
position clock and the protection of reads, the write coordinator, the forwarder of a child
and a call it has queued, the application of what a child receives, the reads of a table, and
the members of `EngineDatabase`, maintenance among them. Nothing else keeps a mark of the
state of the instance. So two conditions that hold at once are ranked by the stage of the
operation ([the rule of precedence](#the-rule-of-precedence)), and not by which mark another
field happened to show first.

**The word.** One `int`: the phase in its low bits (`Created`, `Connecting`, `Loading`,
`CatchingUp`, `Ready`), two end marks, `Faulted` and `Closed`, and the mark `Reloading`.
The same word records a stopped maintenance worker, a failure inside
automatic maintenance and uncertainty about retirement. Each change uses
one interlocked operation, so a reader sees the phase and the marks of one moment. A mark,
once set by any thread, survives through close; only `Reloading` is cleared. Every read
loads it (`ReadEpochs.TryEnter`), and it lies alone on its cache lines (`LifecycleLine`):
reads beside a writer measured slower with the word in a small object of its own, for a
reason not established.
- The phase moves under the lock of the state of the database, as the open goes and, on a child
  that [loads again](#loading-again), once more from `Loading` to `Ready`. `Reloading` is set in
  the change that leaves `Ready` and cleared in the one that comes back to it. A child is
  `Connecting` while it has nothing to serve and no connection, the pauses between its attempts
  included, `Loading` from the accepted handshake until the last root is placed, and `CatchingUp`
  until it has applied the transactions up to R.
- `Closed` is set by the close, under the lock of the state, before anything else of the
  close.
- The writes lock orders a fault against the next write or child application.
  The master can fault while persisting or publishing a write. It also faults
  when the work it does for itself until its close, on its store or for its base, ends
  by a failure, since nobody does that work again. The child
  can fault while applying changes. Either role can fault on an impossible
  retirement handoff or a failure inside automatic maintenance. In those
  cases the engine marks retirement uncertain in the same step as the
  fault. Stopping maintenance before mutation preserves service.
- The loss of the master is no mark: a child that lost it stays Ready, serves its reads and
  comes back. A request, and a delete that waits for the reserve, belong to one connection
  and read the end of that one, which its queue holds (`Child/Forwarding/PendingRequests`).

The public state is `Closed` when closed, otherwise `Faulted` when faulted, otherwise the
phase. A read is refused when the word is Closed (`ObjectDisposedException`) or Faulted
(`Unavailable`). While it is Reloading a read that begins waits (`Lifecycle.ReloadWaits`), and
one that has begun, an enumeration or a search between two steps, ends with `Unavailable`,
whether it goes on during the reload or after it.

**After a mark.** What a mark sets going runs after the lock under which it was set, outside
every lock. After `Closed`: the hook of the tests, the wake of every wait for a position
(`PositionClock.WakeAll`), the cancellation of the open of a child, and the rest of the
close (`EngineDatabase.CloseAsync`). After `Faulted`: the hook of the tests
(`BeforeFaultNotification`), on a master the switch of the tests and, if it is Durable, the release of
its store, then the wake of the waits, and on a master the [stop of its
listener](#the-listener-of-a-master) (`EngineDatabase.Fault`). The fault begins the release and the
stop and waits for neither, and neither waits for the other; a close joins both. A fault can come before
the open has set the store or the listener: the open looks at the word right after it sets each, and
begins that part itself. Each step of a fault and of a close runs whatever became of the one before,
and the close reports the first failure of them all. The store is let go also when it could not be ended
before, and what could not begin at the fault begins at the close. One exception: when the
close cannot wait for one of its steps, for want of memory, it ends there. What it has not let go of by
then, the network, the arena and the store, can stay until the process ends, because what was to be
waited for may still use it. On a child the
switch runs under the lock of the writes. A waiter
registers under the gate of the clock and reads the word after that, so a mark set before a
wake reaches every waiter: those registered before it through the wake, those registered
after it through their read.

When retirement is uncertain, the master resets the links to its children
at once instead of reporting an orderly end. A child in that condition ends its
forwarded calls using the evidence of delivery, then stops replication.
Close joins these tasks before releasing storage. See
[reclamation and relocation](arena-protocol.md#reclamation-and-relocation).

**Two words keep a mark of their own,** because a count and its end must change in one
atomic step. Neither decides an outcome alone.
- `Protection.CloseBarrier`: the sign bit and the count of the operations in progress are
  one word, so an operation is either counted before the close or refused after it. The
  close sets the sign only after `Closed` is in the word: on a master at once, on a child
  after the wake of the waits and the cancellation of its open, so that the changes of its
  master are applied until then. A refusal by the barrier is therefore always `Closed`.
- `Storage.Budgeting.MemoryBudget`: its closed charge ends its counter, so a reservation or a
  release that races the close either lands before it or changes nothing. The last step of
  the close sets it, after the arena is freed, because admitted writes still reserve while
  the close waits for them; and the budget, below the engine, reads no state of the engine.
  The refusal of the budget is the lowest condition of the decision it enters: it is read
  first and the word after it, so an operation the budget refuses reports `Closed` when the
  word is Closed (a member added to a write batch, `WriteBatch.Reserve`), and a write of a
  child (`Forwarder.RefusalForMemory`) or a request of a child on the master
  (`RequestReceiver.Refuse`) reports the refusal of the budget only when nothing that
  outranks it holds.

The read mark of the close (`ReadEpochs.Close`) is taken after `Closed` is visible, so every
read that did not see `Closed` entered before the mark, and the close waits for it.

**One scope.** Every operation that the close lets finish enters the barrier through one
scope (`CloseBarrier.Scope`), which its owner moves and never copies, and only its owner
disposes. An operation that ends in one method holds it in a `using`. A submitted write keeps
it in its own state from the moment another thread may give its outcome
(`PendingWrite.HoldScope`), and the one method that gives up that state's scope
(`PendingWrite.LeaveBarrier`) is called wherever the outcome is given; a write that ends in
the hold of its own call leaves through its call. The only other exit is the undo of a
refused entry.

### The rule of precedence

Each operation has one decision, the moment its outcome is fixed. After it nothing changes
the outcome, and a completed task keeps it. The stage of the operation ranks the conditions
that hold at the decision.
- **At the call, before admission,** the caller's token comes first, then the instance.
- **Admitted, before its boundary of commitment,** the end of the instance comes first, then
  the token: once admitted, the operation belongs to the instance
  ([checkpoint and journal](../decisions/checkpoint-and-journal.md), "Instance recovery after
  committed publication failure").
- **After its boundary of commitment,** a write ends with its own fate. The token is no
  condition, the end of the instance ends only what the write still waits for, and a
  committed write is never reported as not executed ([mutation
  commands](../decisions/mutation-commands.md), "Cancellation at the commit boundary").

Admitted means a wait registered in the clock, a read inside the protection, a write of a
master inside the barrier, or a write of a child queued for its sender. The boundary of
commitment is the dispatch of a write of a master, or the moment the sender takes a write of
a child; a wait has none.

A decision reads its conditions in the reverse of their rank, the lowest first, so a
condition that becomes true while it reads is seen whenever it outranks what was read before
it. At the call it reads the evidence of its own end (the sequence, or a refusal of the
barrier), then the word, and the token last. Once admitted it reads the evidence first (the
time of reach and the budget spent), then the token, and the word last.

OCE is `OperationCanceledException` with the caller's token; ODE is
`ObjectDisposedException`; U is `Unavailable`; ST is `SynchronizationTimeout`; ST+C is ST with
`CommittedPosition`; IO is `IndeterminateOutcome`. Not Ready is Created, Connecting, Loading
or CatchingUp. During a reload a child is not Ready either, but a wait for a position and a
read are taken as the table says.

| Kind and stage | Order at the decision, with outcomes |
| --- | --- |
| Position wait, at the call | cancelled OCE > Closed ODE > Faulted, or not Ready and not Reloading, U > another history, or a leadership the position does not belong to, `HistoryMismatch` > reached and not Reloading, success |
| Position wait, registered | Another line of leaderships or another load has come: `HistoryMismatch` when the position does not belong to it, else registered again within the same budget. Otherwise Closed U > Faulted U > cancelled OCE > reached within its budget, success > timed out ST |
| A read, at its entry | Closed ODE > Faulted U > Reloading: it waits, and U once the time of the reload is up. A read takes no token |
| An enumeration or a search, at a later step | Closed ODE > Faulted U > its load has ended U |
| A read inside the protection that waits for a publication in progress | Faulted U. A capture for the load of a child and the checkpoint have a token: Faulted U > cancelled OCE. Closed is no condition: the close waits for the read and for that publication |
| Write of a master, at the call, and a batch whose parts the close let go of | cancelled OCE > Closed ODE (the barrier refuses, or `ExecuteAsync` finds no parts) |
| Write of a master, inside the barrier, before dispatch | Faulted U > cancelled OCE > another history `HistoryMismatch`. For a durable call waiting for admission capacity, see the next row. Otherwise the close waits for the write. A fault ends every write admitted and not handed to storage with U, and so does the end of a window in which the store did not confirm, which leaves the master Ready |
| Write of a master, waiting for durable admission capacity | Closed U > Faulted U > cancelled OCE > end of a window in which the store did not confirm U > admission timeout U. Recheck the lifecycle on wake before starting the attempt. Already admitted writes drain during close. |
| Write of a master, dispatched | Its own fate. A fault decides by the write path: a write published before it has its result; the write that failed, and those handed to storage with it or after it, get IO. The end of a window in which the store did not confirm gives IO to a write that may be in the store, and the settlement no second answer; U to one that is not |
| Write of a child, at the call | cancelled OCE > Closed ODE > Faulted or not Ready U > another history `HistoryMismatch` > no master, U not executed > memory, `WriteRejected` |
| Write of a child, queued | Closed U > Faulted U > cancelled OCE > end of its connection U > expiry U. Whoever removes it reads the lifecycle and token there. The master never executes it. |
| Write of a child, taken by the sender | The token no longer decides. At expiry, close or loss, an unanswered call gives U with proof of non-execution (including timely `Closed`), otherwise IO. |
| Write of a child, answered | A refusal by the master stays as it is. A committed write succeeds when its wait for the application ends in success, that is when this child applied it within its budget and still serves at that decision; any other end of that wait, Closed, Faulted, timed out, or a failover that lost the write, gives ST+C, without the bits of the commands of an update |
| The public state, during a fault | Faulted from the moment the mark is set, on both roles, also before Ready; Closed over it |

A step of maintenance enters the barrier and runs only while the state is Ready, which it
reads again under the lock of the writes, under which a fault is set; otherwise it is
skipped. The open of a child is outside the table and keeps its own outcomes: the caller's
token, then the close, then its timeout; the close ends it with OCE. The pairs of conditions
that end in the same type and code are not told apart by their code; the message names the
cause. That of a write which did not run because its master or its connection ended also says that this
call was not executed and that an earlier one may have run under its ID (`Writes.NotExecutedFailure`):
neither node knows whether the call repeats one.

## Schema identity, migration and facade integration

The JSON/compiler catalog owns stable positive UInt32 type, field and index identities;
renames preserve IDs, deletion does not recycle IDs. In the descriptor the top array is
`EntityTypes`, an index carries its own `Id`, and an index has no kind: one secondary
structure serves equality and ranges. A part of an index key is a field of the entity type
or, by the owner's decision of 14 November 2026, a path from such a field through owned
values to a field inside them. An absent owned value on it makes that component null. By the
decision of 1 January 2027 ([index access](../decisions/index-access.md#selected-explicit-declared-index-access))
a path may go through one List, Set or Map, by the word `"Element"`, `"Key"` or `"Value"`, and the
entity is then found by each member; without a member it is not in the index. Persist a monotonically increasing
catalog version plus deterministic layout fingerprints. The builder and JSON reader
use the same compiler, including persisted Unique index flags in schema fingerprints.
Bind .NET classes/generated views once per schema version;
dynamic access uses field handles from that same metadata. Exact namespaces and method
spelling follow the facade project; they do not change these engine guarantees.

Use the accepted type/collection/reference restrictions from
[schema and types](../decisions/schema-and-types.md), not the scalar-only subset of an
early facade. Preserve the facade's opaque position. A
position is a nonzero 64-bit history identity and a 64-bit sequence. Sequence zero is
the initial prefix of a new history, with nothing applied yet; it is a valid position
for a wait and on the wire. Every committed transaction is given a positive sequence,
starting at one. SQL positions stay in the positive Int64 range and refuse overflow. Store stable
database identity separately and bind it in connection/open context. History is
generated on create/explicit restore and preserved on ordinary reopen. Revision,
position, schema version and operation token remain different types.

The database name (`DatabaseName`) is what the application configures beside the
database identity and the history: the same on the master and every child. The identity
stays that of one store (Durable) or one run (MemoryOnly), and the history that of one
line of positions; none of the three stands in for another. Two stores may share a name,
and a restore keeps a store and its name and starts a new history. The catalog of a
Durable store, version 2, holds the name after the database identity and the history, in
the form of the handshake; a catalog of version 1 is unreadable. A store is created with
the name of the options that create it and keeps it: there is no rename in place, and a
database under a new name is a new store. An open reads the stored name before it
compares the schema: another name fails the open with `InvalidConfiguration`, whose
message names both names, and a name field outside the rule makes the catalog unreadable,
as damage does. The engine checks the stored catalog — its readability, its name and its
schema — inside the provider's open, before the leadership number advances
([one store has one master at a time](#diagnostics-backup-and-deployment-boundary)).

Migration is explicit, eager and offline, by the owner's decision of 15 December 2026
([Q03](../decisions/schema-and-types.md#q03-how-should-the-schema-change)). A separate tool
runs while the master is stopped: it reads the source store with the old schema, converts
the saved roots of the changed entity types in bounded batches with the application's C#
converters, validates the result under the new catalog (unique indexes included) and
writes it to a new target store. No running master migrates, and no second native arena
exists for the conversion. The source store is never modified: a converter that throws, a
failed validation or a crash leaves it as it was, and the target is discarded or written
again. The master is then opened on the target with the new schema; children reload it
completely. Old schema-bound inputs fail validation against the new schema. Migration
exists for a Durable store only: a MemoryOnly master has no saved roots to convert, so its
schema is changed by opening it with the new one. No mixed-layout reads or lazy
conversion.

Facade integration must expose/retain operation tokens before dispatch, authoritative
status and expiry, expected revisions, complete WriteBatch boundaries, explicit partial
commands, direct index handles, dynamic/protected reads, resource errors and diagnostic
context. Complete the existing facade toward these contracts; its current signatures
and managed data stores are not a substitute for implementation. Do not publish an
unversioned durable/wire format while those integration tests are absent.

## Initial bounded settings

These are implementation starting settings, **not measured optimal values or new SLOs**.
Expose public workload limits through options and validate relationships at open;
allocator details remain internal tuning. By the owner's decisions of 15 November 2026
the instance budget is an option whose default is computed when the instance opens: half
of the memory the .NET runtime reports as available to the process. That is the physical
memory on a machine without limits; in a container it is by default three quarters of the
container's limit; a heap hard limit configured for the garbage collector lowers it. An
application may set the budget explicitly. It has to when one process opens several
instances, because each instance computes its default from the whole, and it should
whenever it limits the heap of the collector, because that setting says nothing about the
native memory the engine needs. The budget is enforced in either case. A
timeout or a limit below that an
application can observe is an option with this starting value as its default, never a
constant in the code; "configurable" in a row is not the complete list of such options.
By the owner's decision of 15 November 2026 a limit exists only where the engine cannot
work without it or a resource cannot hold the work: no default turns ordinary load into a
refusal, and where it can the database waits or slows down instead of refusing.

| Limit / setting | Starting value |
| --- | --- |
| Root encoded size, including owned data | The instance budget bounds capacity. One String or Binary value is bounded by the storage format. A new lifetime also needs an addressable root slot. |
| Explicit WriteBatch | Local snapshots and execution use the instance budget. A new lifetime needs an addressable root slot and a durable append needs capacity in the journal. The application chooses the number of operations and their size. |
| Internal group | Up to 32 operations / 8 MiB; 1 ms collection delay for a durable commit only, not built before S27; never split a WriteBatch |
| Queued write input | No limit of its own, by the owner's decision of 15 November 2026: neither on the number of requests nor on their bytes. A write waits for its turn, what waits is counted in the instance budget, and a write is refused only when the budget cannot hold it |
| Storage recovery wait / SQL failure deadline | 30 s from the end of the first attempt that failed (`PersistenceRecoveryTimeout`), which a send begun within it may outlast / 5 s without progress per attempt (`PersistenceAttemptTimeout`), configurable; `IndeterminateOutcome` when an uncertain commit is not settled within the wait. The master faults then, unless the store answered in it and did not confirm |
| Position wait (`SynchronizationTimeout`) / wait of a read for a reload (`ReloadReadTimeout`) | 10 s / 2 s over the whole reload, configurable, zero for the second refuses reads during a reload at once; cancellation allowed for position waits |
| Scan/query temporary memory and execution | No limit by default, by the owner's decision of 15 November 2026. An application may set a limit on the memory an enumeration remembers and on the engine time of a read, for the database (`ReadMemoryLimit`, `ReadTimeLimit`); only time inside the engine counts, not the time a caller spends between two items. That memory is not counted in the instance budget |
| Child open | 30 s to reach the master and between two parts of the load, configurable; then the open fails with Unavailable |
| Master leadership | Taken at open; a second master on the same store is refused at once. The leadership number is checked in every transaction that changes the store; the leadership session every 5 s, configurable (`LeadershipCheckInterval`). A store remembers the last 1,000 leaderships that wrote something, the current one among them |
| Retained operation outcomes of a MemoryOnly master | No limit of its own, by the owner's decision of 15 November 2026: counted in the instance budget; an unexpired outcome is never dropped, and a write is refused only when the budget cannot hold it |
| Empty native reserve / compaction headroom | One 4-MiB segment / at most 64 KiB for retained relocation copies and the next destination, plus metadata |
| Checkpoint saves | Up to 1,024 roots or 4 MiB of keys and rows, and 16,384 removals, in one save, each one transaction; between two saves, naps of 100 ms while the share of its work done, times 0.9 (PostgreSQL's `checkpoint_completion_target`), is at least the shares of `CheckpointAge` elapsed and of `CheckpointJournalBytes` written since it began; no pause behind that schedule, at a close or in a checkpoint a test starts; after a failed checkpoint a pause that doubles from 100 ms up to `CheckpointAge`; the failures in a row show in the local status; while the store has not returned from two calls of earlier checkpoints, each one that is due fails |
| Checkpoint trigger / journal hard limit | A checkpoint starts after `CheckpointJournalBytes`, 64 MiB, of journal since the base position or `CheckpointAge`, 5 s, after the oldest change the base is missing. No hard limit by default, by the owner's decision of 15 November 2026. An application may set one, and appends beyond it are then refused; that setting is not built yet. Without one the time of a recovery grows with the journal not yet saved |
| Durable receipt budget | No limit by default, by the owner's decision of 15 November 2026; an application may set one, with conservative admission reservation and periodic actual-size reconciliation as before |
| Retry window / generation admission duration | 15 min configurable / 60 s internal |
| Shared pending replication / per-peer I/O buffer | `PendingDeliveryByteLimit` defaults to min(32 MiB, 20% instance budget). One largest transaction is exempt. Each connection uses fixed frame buffers. An idle child's connection keeps the pieces of the buffer of transactions of several frames, as many as the largest transaction it applied took, charged to the child until it needs memory for its stream or for a write, a lookup or a lock request of its own (Assembly). A root of a write batch above 64 KiB that a child's request refers to is held in whole pieces of 64 KiB, charged by its encoded length, until the request is released |
| Slow peer deadline | Each node uses its own `SlowPeerTimeout`, 30 s by default. It bounds unconfirmed history, except that of a child that loads, stalled sends and the stop of the listener on the master, a third of it the Hello of a new connection there, and each forwarded write and every send of a child that has its load, a standalone Applied included, on a child. On the master a forwarded write waits for memory at most half of the time its call had left, and a pause of the reading at most half of the master's own. |
| Silence of a peer | Each node uses its own `PeerSilenceTimeout`, by default 30 s on a master and 20 s on a child, three milliseconds through one day inclusive: a Ready child for its master, a master for each child from the end of its load on. The peer sends a `Heartbeat` after a third of it without a send. |
| Concurrent child loads | `ConcurrentChildLoadLimit`, 10 by default. A child beyond it waits for a turn before its capture, with the buffers of its handshake only; each turn that frees for another sends it `Waiting`, and the master ends it at its `OpenTimeout` after the last turn that freed. At its turn a load reserves its buffers and waits, oldest first, while the budget cannot hold them |
| Pauses between the attempts of a child to reach its master | `ShortestReconnectPause`, 100 ms by default, doubled after each attempt up to `LongestReconnectPause`, 5 s by default. An open tries until `OpenTimeout` has passed, a child that has been Ready until it closes. After an answer that a person has to mend every pause is the longest |
| Pauses of a child that waits for memory | 100 ms doubled up to 5 s, constants; freed memory ends a pause. A master accepts again 100 ms after its listening socket failed, a constant |

An internal group or a batch of base application takes a transaction
larger than its limit alone. For pending replication the agreed bound
excludes one largest transaction from the sum of the unconfirmed encoded
changes, including transaction headers. This lets a large transaction
and a following small change reach a healthy child together. The limit
bounds accumulation. None of these limits refuses a transaction for its
own size. The MemoryOnly engine charges memory by structure, and reserves before
it acquires and before a transaction can publish. A native segment is charged at its
grant with its managed metadata, the empty reserve, unused slots and alignment tails
included, and released when it is returned; native slots within a charged segment add no
second charge; the nodes of the secondary indexes are native blocks. A managed structure
that grows with the data — root pages, the tables and overflow buckets of the primary
indexes, the arrays of the text table, collection tails, the retirement queue,
publication scratch, the buffers of connections and of a load in transfer, a child's key
set — is charged by the bytes of its backing array when it grows: the new array is reserved before it is allocated, and the old one is released
when it is dropped or, for a generation a reader may still hold — the replaced table of a
primary index, a replaced directory, a leaf of the text locator that a change replaced or
dropped and a branch of its pages that a change dropped —, once the reads that could hold
it have left, so a replacement is charged while its predecessor is held. The buffers of a
connection on the master are charged from the turn of its child: before it, the connection
holds only the buffers of one frame of the handshake, which are not charged, and at its turn
the load reserves its frame buffers, the scratch of its receiver of requests with the starts
of as many descriptors as the largest root of the schema has, so that the check of a root
takes no memory afterwards, the payload of its framer and the first piece of its copy buffer
together. A master also holds from its open, charged, the import that checks and places the
roots its children forward and the members of its batches, with the starts of the same
descriptors ([storage and maintenance](storage-and-maintenance.md#the-memory-budget), "The
import of a master", gives its bytes). Small fixed bookkeeping — the owner objects of the
structures, weak references, fixed directories, the headers of each entity type and each
index — is not charged object by object: a headroom computed from the schema, the options,
the leaderships of the store and the read slots of the host when the instance opens covers it
and is reported as its own figure ([storage and maintenance](storage-and-maintenance.md#the-memory-budget) explains
each part). Every write unit — an ordinary write, a batch, a child transaction, a write a
child forwards and the request it arrives as on the master — reserves one estimate by one
rule: a base for the unit, a constant for each member, and the lengths of what the unit
holds of its input, including independently retained keys. The input
of a batch is charged at addition. Count the encoded length, retained key
and the member constant, and with the first member also the base and a constant for the
builder; the reservation comes after every check of the addition and after the snapshot
it builds. A refused addition on a master first frees what is retired and no read holds, and
tries once more; unlike a forwarded write, it does not wait for reads to leave. An ordinary
write, a child transaction and a forwarded request reserve their
estimate when they start — the base, the member constant for each member and the encoded
commands of a partial update — and release it when they end; a write a child forwards, and a
batch committed on a child, also reserve the encoded length of the request once it is encoded and
before it is sent. Their
values are charged where they land, in the root image of the arena, which is one workspace
charged at its size, in the native blocks and in the connection buffers. Reservation and release are one atomic
counter. The budget includes native read scratch when the engine owns it. Managed
enumeration workspace uses the separate read budget. Application memory and garbage
awaiting collection are outside instance admission, and the budget is not an exact cap
of the memory of the process. The retained history has its own byte and age limits.
[Storage and maintenance](storage-and-maintenance.md#the-memory-budget)
describes the budget with its constants and the wait of a child.

A transaction that exhausts the byte budget is refused with `WriteRejected` and `Memory`.
When all addressable root slots are in use or permanently exhausted, a request for a
new lifetime is refused with `RootSlots`. A free root slot can be reused without reserving
a new page. If a root slot can be addressed and its new backing cannot fit, the reason is
`Memory`. A resource refusal of a complete batch has no `OperationIndex`. Local batch
addition can report `Memory` synchronously before queueing or transmission. It keeps the
previous members and leaves the failed addition available to retry.

A refusal leaves installed data, revisions and position unchanged. It returns the
reservations it did not use and every slot, handle and block it prepared. Capacity that a
structure grew during the attempt stays with the structure, charged and reusable by the
next write; a native segment the unwind leaves empty goes to the reserve or is returned,
as any empty segment. Storage still protected by another owner remains charged. A dropped
managed reference ends its ownership charge; collection happens on the runtime's schedule.
Report both effects separately in peak evidence. The 1.5x peak target uses the steady
reference baseline before growth.

## Diagnostics, backup and deployment boundary

Diagnostics report role/lifecycle, history/schema, published/applied/base cursors,
known master progress with observation age, pending delivery, retained journal/receipts,
queue reservations, native/managed storage breakdown, compaction and failure reasons.
Unknown master progress is explicitly unknown, not zero lag. Master-status forwarding
has a bounded timeout and cannot stall ordinary local reads. Host registration/path,
authentication and network policy belong to the embedding application.

Infrastructure performs PostgreSQL backup and restore. Restore procedure: stop the
old serving master, restore to a separate target, open that target for offline
validation, explicitly activate a new history, load/validate the single arena,
then expose readiness and let children fully reload. Preserve the original target
until verification. A failed validation never changes the serving connection to the
unverified target. No Lattice backup-launch or force-maintenance endpoint is required.
Deployment-specific backup retention, RPO/RTO and pod resource requests are operational
inputs, not unresolved engine algorithms or promises of automatic failover.

**One store has one master at a time, and the engine enforces it.** Decided by the
owner on 14 November 2026; it replaces the earlier precondition that left this to the
host.

A Durable master takes the leadership of its store when it opens: a session-level
PostgreSQL advisory lock, held on a connection of its own for as long as the instance is
open. While that session lives, the open of any other master on the same store fails at
once with an error that names the reason. It does not wait, and nothing is taken over
from the master that holds the store. PostgreSQL releases the lock when the session
ends, so a master that closed, or whose process died, frees the store without any action
of the engine. A master that faulted, also before it was Ready, closes its session as soon as the
turn of the store in progress and the checkpoint in progress end, without waiting to be closed, for
its children or for a call that was given up. The provider
asks the server to end a session whose client went silent within about 11 seconds, by
TCP keepalives and `tcp_user_timeout`, and pins the server settings its reasoning
assumes ([hosting](../guide/hosting.md)).

An open that fails leaves the store free when it returns, whatever it failed on, so that an open
right after it is told what is wrong with the store and not that another master holds it. The
provider ends its transaction and unlocks the store on the connection it has. Only when the open
was cancelled or ran out of its time, or that connection has ended, is the store free a moment
later, with the end of the session: on a network gone silent, once the server has noticed it.

An open refused for the stored catalog changes nothing (decided by the owner on
19 December 2026). Once the provider holds the store exclusively it reads the catalog
and calls the engine's check (`ILatticePersistenceProvider.OpenAsync`), and only then
advances the leadership number. A catalog that is unreadable, of another database name
or of another schema ends the open there: the provider releases the lock, and the error
reaches the caller unchanged. The leadership number is the one it was, so a master running on
the store, or taking its leadership back after its session ended, keeps leading (How the
provider opens a store, below).

The number has two halves of 32 bits. The high one advances at each open, from 1 in a new
store. The low one is random, drawn by the engine for the open, so that a leadership lost by a
failover and the one that takes its place in the order have different numbers. The same
transaction enters the leadership with the last committed sequence as its start, and the
head gives the engine the last 1,000 that wrote something, the one of this open among them.
The engine refuses with `Unavailable` a line that does not ascend, or whose last entry is not
the leadership of this open. Positions name their leadership from it
([the leadership of a position](write-path.md#the-leadership-of-a-position)).

A master that lost its leadership while its process lives must not change the store
either. Taking the leadership advances a leadership number kept in a row of its own.
Every transaction that changes the store — commit, base application, cleanup, receipt
retirement, migration — reads that row under a shared lock and commits only when the
number is still its own; the row is separate from the foreground control row, so the
background applier still does not wait for commits. Base application also reads the count of
commits in the control row, without a lock, and commits only when it is at least the count
this master last saw confirmed; it counts its own transactions as well, and commits only when
that count is the one last seen confirmed. The number alone does not show that a failover lost
a commit or a transaction of the base. The master also checks its leadership session at a
configurable interval. When the session has ended, writes pause
as during any unavailability of the store, and the master tries to take the leadership
again within the storage recovery wait. It goes on only when it holds the lock again, the
leadership number is still its own, the store confirms a commit and holds everything the master
saw confirmed. While the store answers and does not confirm, the master stays Ready and asks
again (How a failure of the store ends, below); in every other case it becomes Faulted and a new
instance has to be opened. No transaction of a master is
committed after another master took the store. The activation of a restored store takes the
leadership as an open does.
The check runs every `LeadershipCheckInterval`, 5 seconds by default, under the same turn
of the session as a commit; the wait is `PersistenceRecoveryTimeout`, 30 seconds by
default. A master that nobody writes to learns only by this check that another master has taken its
store, also when that one held the lock for a while before it advanced the number: up to one
interval later. A master whose store is silent becomes Faulted `PersistenceRecoveryTimeout` after the first
attempt without a word of it, that of this check at the latest (the silence of the store, below), and until
then its reads can be old ([one store has one master](../decisions/replication-and-hosting.md)).

**How a failure of the store ends.** A provider reports each failed change of the store
as one of three kinds (`ILatticePersistenceSession`): a definite rejection, an unknown
outcome, or the loss of the leadership. The engine alone decides what each means for a
write.

- A definite rejection: the store said that it rolled the transaction back. The writes of
  the group end with `Unavailable`, and the group is not sent again. Nothing of it is
  published, every reservation and claim it held is given back, no receipt is stored,
  and the master stays Ready, so the next write runs as usual. When the connection ended
  after the rejection, the next call reports the loss of the leadership, and the master
  takes it back as below. A rejection that comes after the engine has given the commit up
  counts too, as long as nothing else has decided (A call that does not return, below).
- An unknown outcome, or the loss of the leadership: the master takes the leadership
  back as above and then settles the group by its identity. When the store holds the
  receipt of its first operation, the group committed and is published; when it does
  not, the same group is sent again. A loss of the leadership sent nothing, so the group
  is sent again without a lookup.
- Meanwhile the writes of the group wait, and so do the writes queued behind it. Reads
  go on from what is published, and nothing is published while an outcome is unknown. A
  write cancelled before its group was handed to the store is withdrawn and never runs
  later, and an admitted write does not expire before its outcome; once its group is with
  the store, a write waits for the outcome of the group even when its caller cancels it.
  No caller's token reaches a call to the store, since a token that fires during a call
  ends the connection that holds the leadership: the caller stops waiting, and the call
  has its own attempt.
- While a synchronous standby of the store is away, the confirmation of the leadership over a
  new connection is an unknown outcome itself: the store is still the master's own and has not
  confirmed what it holds. The engine tries again until the recovery ends, and the master then
  goes on (A store that answers and does not confirm, below).
- The engine waits for one call to the store at a time, in a turn handed on in the order the callers
  came (`Writes.StoreTurn`). A write behind a large group that makes progress waits for it, and
  one behind a call that makes none does not wait for ever: the wait for the turn is long
  enough for a first attempt, a recovery and a last attempt, and starts again with each
  handover and each progress (the table below). When that
  bound passes and the store has not ended, every write prepared and not dispatched, and
  every one that waits for its lookup, ends with `Unavailable`, as nothing of it was sent,
  and the master stays Ready; a write behind it in the order of its entity takes its place
  and waits with a bound of its own. A status request answers `Unknown` within its own
  deadline; the check of the leadership tries again at its next interval. The master faults
  only when the store has ended.
- A turn that looks up receipts looks up every retry, write forwarded by a child and status
  request that waits then, in one query. When the connection that holds the leadership has
  ended, the master takes the leadership back within the same deadline and makes the query
  again, as long as a write waits for it; a status request alone makes one attempt. A query
  the store refused ends every write that waited for it with `Unavailable`, and the master
  stays Ready: none of them was executed again, and each can be repeated with its ID.
- One deadline, `PersistenceRecoveryTimeout` from the end of the first attempt that failed, whether
  its call has returned or not, bounds the recovery: each confirmation of the leadership, the lookup
  of the receipt, and the start of a send. A group sent again before it passes goes on past it while it makes
  progress, as a first send does; when that send fails too, nothing more is sent
  ([Q110](../work/open-questions.md#q110-does-a-master-go-on-when-a-group-sent-again-loses-its-connection-after-the-recovery)). When the
  deadline passes, or another master has taken the store, the writes of a group that may
  have committed end with `IndeterminateOutcome`, every other waiting write with
  `Unavailable`, and the master becomes Faulted, unless the store answered before the deadline and
  did not confirm. The application settles an
  `IndeterminateOutcome` by its operation ID after a reopen. When it passes after the lookup
  found nothing and before the send, the writes of the group end with `Unavailable`, as
  nothing of them is in the store, and the master stays Ready.
- The silence of the store is a time of the master beside that deadline, and as long
  (`Writes.AttemptProgress.SilentSince`). It begins at the end of the first attempt without a word of the
  store since its last one, and goes on over the ends of recoveries and from one holder of the turn to the
  next. A question that the end of its recovery cuts before it was made is no such attempt, since nobody has
  asked the store. One that got no thread for its whole attempt is. Once the silence has lasted
  `PersistenceRecoveryTimeout` the master becomes Faulted, and who still waits is told as at the deadline. A
  word of the store is the answer to a call under the turn that is still waited for: a success, a definite
  rejection, or the answer to a confirmation of the leadership that the store does not confirm. A report of
  progress before the end of its attempt ends the silence as a word does. Otherwise a lookup that got no thread
  within its attempt, and so was never made, could end the master: a large commit behind it goes out over the
  same connection, goes on for longer than this time and then loses that connection, and the store would not be
  asked once more. A time in which nothing was asked does not count: the silence ends when the turn falls free,
  and the next call, the check of the leadership at the latest, has a whole attempt and the whole time after it.
- The attempt of a call to the store ends once `PersistenceAttemptTimeout` passes without progress,
  which the provider reports for each stretch of a large commit or save it sent and each
  statement of it that the store completed. What then becomes of the call is said below (A call that
  does not return).
- The master leads only a store that holds everything it saw confirmed. A confirmation of the
  leadership also compares the counters of the store with those of the last commit the
  master saw confirmed, or of the one whose outcome is unknown: the sequence, the last root
  ID and the count of commits, which every commit advances, also one of refusals or of the
  admission state alone. Other counters mean that
  the store lost a commit the master acknowledged, as after a failover of PostgreSQL to an
  asynchronous standby that had not received it: the master becomes Faulted at its next
  write or its next check, and commits nothing on that store. The count of the transactions of
  the base has to be at least the one the master last saw confirmed. It shows a failover that
  lost only those, a checkpoint or a new partition of the journal: no write is lost, but the
  next checkpoint would build on what is not there
  ([checkpoint-and-load.md](checkpoint-and-load.md), Checkpoint, 4). A save or a move of the
  base that comes before the check is refused by the same two counts.

**A call that does not return.** A driver can keep a call for minutes after its token has fired, or for
ever, and can block the thread that calls it. So the engine keeps the end of each attempt itself, for the
four calls under the turn: a commit, a lookup of receipts, a removal of receipts and a confirmation of the
leadership (`Writes.Calls.SessionCall`). Each is made on a thread on which nobody waits, and its caller waits
for the call or for the end of its attempt, whichever comes first.

- The run that stores the writes makes its own calls (`Writes.Calls.StoreRun`). It goes on, on a thread of the
  pool or on the one on which the provider ended the call before, until it waits for the next call. The call is
  made only then, with nothing of the run left on the thread. So a commit costs no hand-over to another thread
  while the store answers. The run may not block its thread on a call it has started, since that call is made
  only once the thread is free. A run that did would fail at the end of the attempt and not hang. When a provider
  blocks the thread of a call while every other thread of the pool is busy, the callers of the group before it can
  hear their outcome late, once another thread takes them over. Nothing is lost or told twice.
- A status, the rotation, the retirement and the check of the leadership have no such run. Their calls are made
  on a thread of the pool, so a provider that blocks holds up no thread of the application. What follows, also the
  code of the application behind a status, goes on where the provider returned, unless it returned at once or only
  after the end of the attempt: then it goes on on another thread of the pool.
- At the end of the attempt the recovery begins, and only then the token of the call fires, on a thread of its
  own, since the driver can block in it.
- A commit is given up at that moment. Its outcome is unknown, and the master asks for the leadership over
  a new connection while the commit may still be out. The three others are lent nothing, so the provider
  returns from them at their token; the engine waits for one more attempt at most and then gives them up too.
- What a call that was given up says later counts for nothing: it publishes nothing, gives no caller a second
  outcome and changes nothing of the provider's session. A call that ended by itself keeps its result, also
  when it ends in the same moment as its attempt.
- One answer still counts: that the store rolled the commit back. The master looks for it once its store has
  confirmed the leadership, before the lookup and again before it sends the group once more. The writes then
  end with `Unavailable`, nothing more is sent, and the master stays Ready. The recovery ends no later for it
  and no earlier. The rejection has to be that of the last send that was made: after a further send the first
  one settles nothing. The provider takes back its note of the refused commit, by the connection it went over,
  since the same group sent again has the same counters.
- When the recovery ends first, the master looks once more, at the moment in which it ends the recovery for the
  callers. A rejection it has heard by then is their outcome, `Unavailable`, also one that came when the time of
  the recovery was up and the last question was still waited for. One that comes later counts for nothing: the
  callers have `IndeterminateOutcome`. How the master itself ends does not depend on it.
- A call that was given up before it began is never made. Which of the two came first is decided once, under
  the lock of the call.
- The decisions of a commit, its admission state and the memory charged for its entries are lent to it until the
  provider returns, also past the fault and the close, and go back once. A commit that never returns keeps
  these, the session of the provider and the memory budget; the entities, the indexes and all else of a closed
  instance are freed. Each further send follows a confirmation of the leadership, so such commits do not pile
  up while the store is away.
- Once the close has begun no question goes to the store, and the close waits for no call that was given up.
  A call under the turn whose attempt then ends without an answer ends the store, also a lookup or a removal of
  receipts that ends as cancelled. Nothing more is sent: the writes that waited behind it end with `Unavailable`,
  and the last save of the base is left out.

The calls of a checkpoint are given up in the same way: a save at the end of its attempt, a move of the base and
a read of the journal one more attempt later. That fails the checkpoint and not the master. The roots, the
removals and the IDs that a read has collected are lent to the call, and stay charged to the memory budget until
the checkpoint and the call have let go. The close clears the budget, but what was lent stays in memory until the
call returns. While two such calls are out no checkpoint starts
([checkpoint and loading](checkpoint-and-load.md#checkpoint), 3 and 6).

**The calls of an open and of a close.** An open makes three calls: the open of the provider, the recovery with
all its reads of the base and of the journal, and the first commit of the new leadership. The release of the
leadership is a call as well, and so is the close of the session behind an open that failed. Each has one end
and no window (`Writes.Calls.ProviderCall`): for those of an open its `OpenTimeout`, its caller or the close of
the instance; for the release a fresh `OpenTimeout`. Then the token of the call fires, and our provider returns.
One that does not is waited for a little longer and then given up. The first commit, which may return only with
the driver, is given up at once.

`OpenTimeout` bounds what an open waits for from the store. Work of the engine itself under the lock of the
writes, the building of the indexes above all, is finished first. The times below count on a free thread of the
process: while its thread pool has none, an open or a close can end as much later.

| With a provider that does not return at its token | Ends within | By default |
| --- | --- | --- |
| Open, given up in the open of the provider | `OpenTimeout` and `PersistenceAttemptTimeout` | 35 s |
| Open, given up in the recovery, when the close of its session does not return either | `OpenTimeout` and twice `PersistenceAttemptTimeout` | 40 s |
| The same, ended by the caller or by a close of the instance | twice `PersistenceAttemptTimeout` | 10 s |
| Close, with no other call out | `OpenTimeout` and `PersistenceAttemptTimeout` | 35 s |
| Close, beside another call that does not return | `OpenTimeout` and twice `PersistenceAttemptTimeout` | 40 s |
| The same of a Ready master with a child that does not end its side | `SlowPeerTimeout`, `OpenTimeout` and twice `PersistenceAttemptTimeout` | 70 s |

- The release waits after its token for one `PersistenceAttemptTimeout`, but for no more than what is left of
  two since the instance began to end, by its close or by a fault, whichever came first. So the calls before it
  and the release together take no more than `OpenTimeout` and those two. A release that was given up is reported as
  one that the store did not confirm, and the native memory goes all the same. When its timer cannot be made, the
  release is made with a token that has fired, so that the provider discards its connection, and the close reports
  that failure.
- A Ready master releases its store only after its children have ended or their one `SlowPeerTimeout` has passed.
  Otherwise the next master could grant an advisory lock that a child which does not know of the close still believes
  to hold. When the timer of that time cannot be made, the children are reset at once, and one cut off from the network
  can believe so until its `PeerSilenceTimeout`. A Faulted master releases its store beside the end of its children's
  connections, so there that can happen until the child has heard of the fault. This is accepted: such a master has mostly lost its store already, and
  a wait would only keep it from the next one. The two times pass side by side, so a child adds nothing to the 40 s by
  default.
- A recovery that was given up can come to the lock of the writes when the arena is gone
  ([checkpoint and loading](checkpoint-and-load.md#checkpoint)). It gives its memory charge back when the
  provider returns; the close has cleared the budget by then.
- The check of the stored catalog refuses once the token has fired. The provider then releases the store with
  nothing changed, and the number of the leadership does not advance for an open that nobody waits for. A session
  that is returned after the open was given up is closed at once.

**A store that answers and does not confirm.** The recovery (How a failure of the store ends, above), from the end
of the first attempt that failed to its deadline, is a window (`Writes.StoreRecovery`), and one place decides how it ends
(`StoreRecovery.AskAsync`): the store confirmed, another master has it, it did not confirm, or it was not
reached. It "did not confirm" when a confirmation of the leadership in this window ended with
`IndeterminateOutcome`, also one that the end of the window cut short. No other failure says so: a store
that cannot be reached, or that confirms and cannot be read, ends the master. The provider gives that
answer when the synchronous standby is away, and when another session holds the lock of a store that still
has exactly the leadership number of the master: an instance that opens, or an earlier connection of the
master itself that it cannot end. Nobody but this master can lead under its number. Under an earlier one the
holder can, as in a store restored from a backup, so there the answer is `Unavailable`.

At the end of such a window the master stays Ready, and its local status gives `StoreNotConfirming` until
the store confirms. That lasts for as long as the store goes on answering, at least once in each
`PersistenceRecoveryTimeout`. When it says nothing any more its silence (above) ends the master, also in the
middle of a later window. What the end of a window means for the writes and for the master's own work:

- Each write that waits at that moment is refused with `Unavailable` and never runs later, whatever it
  waits for: a place among the admitted writes, the reserve of a delete, a generation, its lookup, memory,
  a read or another write. A write that has just come can therefore wait anything from nothing to a whole
  window; longer only when the store confirms and stops again at once, because the next transaction of the
  master then has a window of its own. A request of a child that still waits for memory for its input is no
  write yet and ends by its own deadline.
- A group that may have committed is told and kept (`Writes.ToldGroup`). Telling: each caller gets
  `IndeterminateOutcome`, once. Every answer is built before the first one is given: when one cannot be built, for
  want of memory, the group ends as any other of unknown outcome, and the master becomes Faulted. Letting go comes only
  with the settlement. Until then the group is
  unpublished and holds its place in the order of its entities, its memory, its inputs with their charge, its
  IDs and the [advisory locks](../decisions/advisory-locks.md#release-uncertain-writes-and-loss) of its callers.
- The master settles that group before anything else of its own goes to the store: it holds the turn over
  the windows that follow, takes the store back and asks whether the first receipt of the group is there.
  There: the group is published once, in its place and as it was sent, to the children too. Absent: it is
  given back. It is never sent again, since a caller that was told may have submitted the write under a new
  ID.
- The question is whether the receipt is there, never whether its ID has expired. The generation of the
  group stays unretired until the settlement, because retiring one is a transaction of the master and waits
  behind the group. The ID counts from its admission as every ID does. So after an absence longer than
  `OperationRetention` a status and a new repeat say `Expired`, whether the write is there or not.
- A repeat of a told write joins it and waits over the ends of windows, up to its own
  `OperationAdmissionTimeout`: the outcome if the group is there, `Unavailable` if it is not, and the same
  ID can then be sent again. A repeat that joined an attempt of which nothing was sent ends with it. One
  whose receipt could not be looked up ends with `Unavailable` too, and its text says that an earlier call
  may have run. A status by ID is `Unknown` until the settlement.
- The check of the leadership does not hold the turn for a window: it ends at the first answer that the
  store does not confirm and asks again at its next interval. It refuses no write.
- A generation that became due during the absence is rotated as soon as the store confirms and nothing is left
  to settle, whichever call found the store back: the confirmation ends the wait of the rotation
  (`DurableStore.WaitForRotationAsync`), which takes its turn behind the told group, and the children are told
  at once.
- A child gives a new write the generation it was told last, which is over after an absence of about
  `OperationRetention` or longer. So a new write of a child that waited at the master when the store came back,
  or comes before the child has the new generation, is refused with `OperationExpired`: it never executed, and
  the caller submits it as a new write. This lasts no longer than the child needs to learn the new generation,
  since the commit that saves the expiry of the first such write rotates the generation too.
- A close ends the window at once. The told group then stays in doubt, and its receipt decides after a
  reopen.

What ends a window has the last answer that the store does not confirm as its inner exception, or without one
the last failure.

*Known limit.* An old primary that never saw the open of this master has an earlier number. When another
instance opens the store there and waits for the standby with the lock, and this master meets that server
for a whole window, it is told `Unavailable` each time and becomes Faulted. Nothing is lost; the
application opens the store again.

**What PostgreSQL has confirmed.** A call that changes the store is confirmed when it ended
without an error, its token has not fired, and PostgreSQL did not warn during it that it gave up
waiting for a synchronous standby. When such a wait is cancelled, by the token of the call or by an
administrator, the commit stands on the first server alone, and PostgreSQL answers with an ordinary
success behind the warning (`SyncRepWaitForLSN` in `syncrep.c`). The provider knows the warning by
that source file, since its text is translated and its code `01000` belongs to other warnings too,
and pins `client_min_messages` to `warning`, or a default of the role could hide it. A change that is
not confirmed and was not rolled back is an unknown outcome. Whatever a commit allows afterwards, as
the removal of old partitions after a move of the base, begins only once it is confirmed. Every call
goes through `StoreConnection`, which decides this in one place.

The PostgreSQL provider sorts the errors of severity ERROR into three kinds, whatever their
code, for a commit, a save and a move of the base alike. After one that names a statement of
the transaction it sends a ROLLBACK on the same connection. The connection that holds the
leadership is kept when the ROLLBACK is answered and discarded otherwise; the next call that
needs it then reports the loss of the leadership. The connection of the base is discarded after
every failure, and the next save or move opens another.

- The error names a statement before the COMMIT. The transaction rolled back, and the call is a
  definite rejection, also when the ROLLBACK gets no answer.
- It names the COMMIT. That is a definite rejection only when the ROLLBACK after it is
  answered. PostgreSQL also reports an error of what it cleans up once the commit is durable;
  its process then finds that it cannot abort a committed transaction and ends in a PANIC
  (`CommitTransaction` and `RecordTransactionAbort` in `xact.c`), so it answers nothing more.
  Without the answer the outcome is unknown.
- It names no statement. The outcome is unknown. PostgreSQL has answered the COMMIT by then: a
  cancel by an administrator that arrives while the commit is written stays pending, and a
  server that logs the duration of the statement raises it after the answer
  (`exec_execute_message` in `postgres.c`).

Read in the source of PostgreSQL 14 and 18 and seen on both, with Npgsql 10.0.3.

A commit checks the leadership number inside the update of its control row, a transaction for
the base in a statement of its own. Each says by a failed cast that its check failed; any other
error of that statement, as of a full disk, is a rejection like that of any statement. After
the failed check of a transaction for the base another master leads. After that of a commit the
provider reads the row again behind the ROLLBACK: when the number is no longer its own, the
counters are not those it last committed, or the connection has ended, the session no longer
leads, and only otherwise did the check refuse the request itself.

A connection known to have ended sends nothing and is a loss of the leadership, for a lookup as
for a change. Every other failure — a lost connection, a FATAL error such as an administrator
ending the session, a cancellation after sending — is an unknown outcome, and the connection is
discarded.

**How the provider takes the leadership back.** On a new connection, in this order:

1. The advisory lock, which proves that the server process of every earlier connection has ended.
   A process that waits for a synchronous standby does not notice that its client is gone and keeps
   the lock. When the lock is held and no other master has the store by step 2, the provider ends the
   process of its own that held the lock last, and the engine asks again. It knows that process by its
   ID and its start time: an ID alone comes again, after a restart or on a promoted standby, and could
   name another master that is opening. While a commit is in doubt it may leave the process alone, as said
   below.
2. The leadership number, read with the counters in a statement of its own, whose snapshot follows the
   lock. Its high half counts the opens of the store; its low half is random and orders nothing. A later
   count, or the same count with another low half, is another master, and the leadership is lost at once.
3. A commit that changes no value, under the check of the number just read. It lies in the log behind
   everything the session sent, so once PostgreSQL has confirmed it, a synchronous standby holds all of
   that too. When it finds another leadership number, the leadership is lost. When it is not confirmed,
   because the wait for the standby or the connection ended, or when PostgreSQL refuses it, as on a full
   disk, the connection is dropped and the outcome is unknown.
4. The comparison of the number and the counters with what the session saw confirmed. When the store has
   less, or an earlier count of opens, it lost something, and the leadership is lost.

A commit in doubt may still be on its way to the earlier process, as over a slow network. Ending the process
would throw away what has arrived, and the commit would be sent again from its beginning, as often as the
recovery wait allows. So the provider then ends it only when it waits for the standby, or when
`pg_stat_activity` shows it as `idle`: it has nothing of the commit yet, or is done with it. From the
first message of a commit to its end the state is `active`, or `idle in transaction` behind an error barrier
of a large one. In these and every other state the process is left alone, also when it waits for something
else, such as a lock on a table. The answer is `Unavailable` all the same, so the recovery wait bounds it,
and each attempt looks anew. When the network path dropped in the middle of a commit, the keepalives end the
process. Something in between that keeps the server's side of the connection alive, as a proxy or a pooler can,
prevents that: then nobody ends the process, and the master becomes Faulted.
With `track_activities` off no process shows as idle, and the keepalives end that one too. With
nothing in doubt, as after a commit that PostgreSQL refused, the process is ended at once in any state.
Seen on PostgreSQL 14 and 18.

The comparison comes last because a server is believed only once it has confirmed, when it says "lost" as
well as when it says "held". An old primary that is started again beside the promoted standby can have
fewer commits, or can lack the last open. While it waits for a standby that nobody runs, it must not end a
master whose store is whole on the promoted server. The commit of step 3 changes no value, so it harms no
store that turns out to have lost something.

Only after step 4 is the connection the session's own, and only then does the session take over the counters
it read. A question that was given up before that lets its connection go, and its process is one of those that
step 1 of the next question may end. So while the connection of the session is open, no commit sent
before it is in doubt, and every receipt read over it is on the synchronous standby. The commit runs on
every new connection, also when nothing is in doubt, because equal counters do not prove equal contents:
that old primary can also have counted as many commits, of other writes. While a synchronous standby is
required there, none confirms, and the session does not lead. Without one nothing tells the two apart.

The provider refuses a server in recovery with `Unavailable` wherever it makes a connection. Such a
server answers reads and gives the lock, and may not show everything it has received: a receipt missing
there proves nothing.

A new connection of the base counts only once the transaction by which it advances the count is
confirmed.

**How the provider opens a store.** On its connection, in this order, in which no step may change places with
another. The statements of steps 1 to 3 stand alone, each its own transaction; steps 4 to 6 are one transaction.

1. The advisory lock, which the session holds from here on, between the transactions too. Nobody else opens the
   store or advances its leadership number meanwhile. It does not hold back a transaction that an earlier master
   still has under way.
2. The layout, and then the stored catalog, which the engine checks. Both only read. The catalog is written only
   when the store is created, so it is what the open would read later.
3. A commit that changes no value. A server that does not confirm it keeps its number, as said below.
4. BEGIN, and the advance of the number. It waits for every transaction of an earlier master that holds the
   number, a move of the base among them, and no later one of that master can commit.
5. The entry of the leadership, and then the head. Each is a statement after the advance, so its snapshot holds
   what the earlier master committed while the advance waited. A snapshot taken before would hold an older base
   position, behind partitions that the earlier master may drop after its move.
6. COMMIT.
7. The partitions of the journal that the next commits need and that are missing, each in a transaction of its own.

What a refusal leaves in the store: at steps 1 and 2 nothing has changed. At step 3 no value has. At steps 4 and
5 the transaction rolls back, and the number with it; so it does when PostgreSQL refuses the COMMIT with an
error. A COMMIT that is not confirmed may stand, and at step 7 it does: the store then has the number of an open
that leads nobody, and the next open goes on from there.

A schema that does not exist has nothing to check and no row for step 3. One transaction creates it, takes its
lock and writes an empty store; a refusal there leaves no schema, unless the COMMIT was not confirmed. Step 7
follows.

**What an open has confirmed.** An open leads only once each of its commits is confirmed; otherwise it
fails with `Unavailable`. When its own token fired while a commit waited, the open of the provider ends as
cancelled, and the engine tells an open that ran out of time as `Unavailable`. Both name the standby that
may be away, the engine by the inner exception.

The first of these commits is step 3 of the open. It needs no check of the number, which nobody advances
without the lock that the open holds. A server that does not confirm it keeps its number, so an open that is refused
there ends no master: not the one that runs while a second instance tries to open, nor the one that later
meets an old primary on which an open was tried.

One gap stays. The standby can confirm that commit and leave before it has confirmed the rest of the open,
which advances the number. The open is refused then, the server has a later count of opens, and a master
that still runs on the store becomes Faulted. Nothing is lost, and the application opens the store again.

A new store has no row for that commit, and no master runs on it. While the standby is away the transaction
that creates it is not confirmed, and the open is refused. The store can exist by then, and a later open
with the same schema finds it and goes on.

The provider sends every command without a command timeout of the driver, which counts from
the send of a group that gets no reply before its end; the token of the engine bounds each
call instead. A group or a save of more than 2 MiB, the payload of one statement, places an
error barrier after each statement, so that PostgreSQL answers each as it completes and the
provider reports progress; inside the transaction a barrier commits nothing, and a statement
that fails makes the ones after it fail, until the ROLLBACK of the provider. When BEGIN itself
fails there is no transaction, and a statement behind a barrier would commit alone. So BEGIN
shares its barrier with the check of the leadership, and behind each barrier a `LOCK TABLE`
comes first, which PostgreSQL refuses outside a transaction block and which makes it skip the
statement up to the next barrier. The lock is the one the check already holds on the
leadership table. Tried on PostgreSQL 14 and 18: as the first statement behind the barrier it
is refused on both; as the second it passes on 18. The COMMIT has no barrier
of its own either, only the synchronization that ends the batch: with one the driver would name
the COMMIT for an error that follows its answer. The payload of such a group or save goes as
streams that report progress as the driver sends them. So a group that the store refused keeps
its attempt while the driver goes on sending the rest of it, and is still reported as refused on
a slow link. The driver reads the answers after a refusal without heeding the token, so the
provider cancels the batch itself when the token fires: a refused call that makes no more progress
ends as any other does. An ordinary group or save has one synchronization at its end. It reports no
progress, and the driver gives the provider its refusal only at that end. So on a path that does
not carry one of up to 2 MiB within `PersistenceAttemptTimeout` its outcome is unknown, refused
or not: a refusal that comes later is not heard (below). The group can still commit late, when the system
had taken all of it from the driver. Otherwise
it is sent again, and the master is Faulted when the recovery ends.

The end of an answer is a message of its own, a few bytes, and the driver reads it without the token
when it disposes of a reader, and keeps a failure there to itself. A network that falls silent
exactly before it would hold the call for ever, and one that ends there would pass for a success. So
the provider reads every answer to its end under the token of the call. The rows may have arrived by
then: a call whose token fires fails all the same, and a lookup reports no receipt as absent.

No statement of a batch returns a row. Npgsql 10 sends a batch and reads its answers at the same
time. When the connection ends, the thread that sends marks it broken and closes the reader from
inside its own send. A row that is read in that moment overwrites the mark, and the closing then waits
for the send that it is itself in: the call never returns, and no token ends it. A batch above 2 MiB
is open to this in every send, because its statements are answered while the rest is sent. In a loop
of 3,588 cuts of such a batch, sent by Npgsql alone, two never ended. So a statement that reports its
end or makes a check returns a column and no row: the driver stops at it as well, and a failed check
is an error. The provider reads every batch in one place and refuses a row there each time: that fails the
call and not the transaction, which the server may have committed, so its outcome is unknown to the
caller. A command that the driver has sent whole before the server can answer does not meet this, so a
read returns rows.

The end of a call is silent while the store takes what the system still holds of it, up to 4 MiB
in the send buffer on Linux. In a commit the answers of the statements break that silence, so it
lasts for one statement at most; a save can end with one large value. The connection of the base
therefore has a send buffer of 512 KiB, unless the connection string gives a size. It bounds the
speed of a save to about its size in each round trip. Linux cuts it to `net.core.wmem_max`, by default
212,992 bytes before 6.18: the silence is then shorter, and a save to a distant store slower.

Npgsql ends a cancelled call by sending a cancel request to the server on a new connection, inside
the token's callback, before it breaks the connection. That callback runs on the thread that cancels the
token. It also runs on a thread that comes to register on a token already cancelled, and Npgsql registers
only after it has sent a command, and again for each row it has to wait for, on the thread that called it
(`NpgsqlDataReader.NextResult` and `Read`).
On a network gone silent that request waits for the connect `Timeout`, twice with GSS encryption at
Prefer, after the lookup of the host name. Whoever ends the connection meanwhile waits for it as well. Over
TLS the driver then says goodbye before it closes the socket, and behind a send that stalled that message
waits until the system gives the socket up. With a silent network that took about 16 minutes on Linux; with
a server process that had stopped it had not happened after 20.

While that request is out the driver reads on, but not past the next statement that returns a column: it stops
there, and leaving the statement waits for the callback (`NpgsqlDataReader.NextResult`). Once the request has its
answer, the read is cancelled, since `CancellationTimeout` is -1, and the driver hears only what is in its buffer by
then. It reports an error at the message that ends the answer, which PostgreSQL sends apart from the error. So a
refusal that comes after the token counts only when it is that of the statement the driver is reading and its end
comes while the request is out. In a large group that is the next answer to come, since each statement is answered
by itself. An ordinary group is answered as a whole, and the driver stops at the check of the leadership, the first
that returns a column: the refusal of a later one is not heard, unless its end happened to come in one piece with
it. A lookup then settles the group, which is sent once more when the store does not hold it. When the receipts
cannot be read before the recovery ends, as behind a long `VACUUM FULL`, the write ends with
`IndeterminateOutcome` and the master is Faulted, although the server is healthy. Read in the source of Npgsql
10.0.3 (`NpgsqlConnector.PerformUserCancellationUnsynchronized`, `NpgsqlReadBuffer.EnsureLong`) and of PostgreSQL 18
(`send_message_to_frontend` in `elog.c`).

So the provider lets no caller wait for the driver where it can. The driver gets a token of its own for each
call but a commit, on whose token nothing else hangs. When the token of the call fires, the caller first stops
waiting for the driver. Only then, when it is no longer inside the driver, does the provider cancel the driver's
token, on a thread of its own, and it ends the connection behind the caller, on another one. In the other order
the caller could come to register on a cancelled token and wait for the cancel request itself. A read of the base
or of the journal, which its caller takes row by row, returns so at each step and at its end, and a row that the
driver holds already costs no change of thread.

Only a commit and a save still wait for the driver. They carry what the engine lent, so they return only with it;
the engine gives them up meanwhile. A commit, whose token is the driver's, can also hold the thread that called it
until the cancel request has its answer: the engine waits for no such thread (`Writes.Calls.SessionCall`).

An open that fails waits until its own connection has ended, so that the store is free once it returns, or a moment
later when only the end of the connection frees it. It waits no longer than its token allows. Once it was cancelled
or is out of time, the connection ends behind it, and an open meanwhile says that another master owns the store and
can be repeated.

A close waits for the connections of its session no longer than its own deadline: for the one it releases the
store on, or the one on which it cut the check of the leadership, a lookup or a removal, and for those of the
base. It does not wait for a commit or a save that was given up and has not returned. Beside such a commit the store
may not be free yet: PostgreSQL frees it when it notices that the connection has ended. An open meanwhile says
that another master owns the store and can be repeated. A save does not keep the store, but an open waits for its
transaction as long as the server holds that.

The engine never cancels the token of a call to the provider on a thread whose blocking stops other work. It is
cancelled on a thread of its own (`Writes.Calls.CallToken`) and not on one of the pool, which is the application's
too and gets a new thread only after a while.

Only a call whose token fired costs threads of its own. On a network gone silent they are two at most that last,
one for the connection that leads and one for that of the base, since no new connection comes as far as a
statement: each until its cancel request ends, after twice the connect `Timeout`. An open that was ended costs one
in the same way. A server that takes new connections and then answers neither a statement nor a cancel request
holds one for each attempt that ends in that time: with the default times seven of the writes, a commit and the
six questions of its recovery, and as many of the base at most. When the system gives no thread, as in a process
at its limit of them, the token is cancelled and the connection ended on one of the pool instead: the call is
given up all the same.

Four waits can still hold a thread of the pool. One is that of a commit whose token fires just before the driver
registers on it (above). In two others the driver goes on by itself, where the provider cannot move it: it
waits for the cancel request when the answer to its call comes meanwhile, and over TLS for its goodbye behind a
send that stalled. The last is that of another provider, one that blocks the thread of its call and never
returns: the call is given up, but it keeps the thread of the pool on which it was made.

A cancel request can also reach the server after the answer to its call, and cancels what the same server
process runs then: a group that has not committed yet would be rolled back, and a commit that waits for
a synchronous standby would stop waiting. So a call whose token has fired is over even when its answer
arrives: a read ends as cancelled, a change is an unknown outcome, and the connection is dropped. An
administrator's cancel is told by PostgreSQL alone: a group that has not committed yet is rolled back,
its writes end with `Unavailable`, and the connection stays in use.

**How the bounds of one durable write combine.** A write meets them in this order. All count on
one monotonic clock; the engine takes it as two, the operation clock and the leadership clock,
so that a test can move one and leave the other.

| Bound | Length and clock | Starts | Starts again |
| --- | --- | --- | --- |
| Room among the admitted writes | `OperationAdmissionTimeout`, for a forwarded write what is left of its deadline when that is less; operation clock | with the call | never |
| The turn of the store | `PersistenceRecoveryTimeout` and twice `PersistenceAttemptTimeout`; operation clock | when the group, or the lookup before it, comes to wait | at each handover of the turn and each progress of its holder |
| The attempt of one call to the store: a send, a lookup or a removal of receipts, a confirmation of the leadership | `PersistenceAttemptTimeout`; operation clock | with the call | at each progress of that call, which only a large send reports before its end |
| The recovery | `PersistenceRecoveryTimeout`; leadership clock | at the end of the first attempt that failed, whether its call has returned or not | after each window in which the store answered and did not confirm, for a group whose callers were told |
| The silence of the store | `PersistenceRecoveryTimeout`; leadership clock | at the end of the first attempt without a word of the store | after each word of the store and each progress of a send, and when the turn falls free |
| The return of a call whose attempt has ended | none for a send, which is given up at once; for any other `PersistenceAttemptTimeout` once more, which our provider does not need; operation clock | at the end of the attempt | never |
| All of these for a store that is silent, up to `Faulted` | `PersistenceAttemptTimeout` and `PersistenceRecoveryTimeout`, 35 s by default, and up to 1 s more after an answer that the store does not confirm. For a master that has nothing to write when its store falls silent, up to one `LeadershipCheckInterval` more than the 35 s, 40 s in all. One `PersistenceAttemptTimeout` more, 41 s and 45 s, when that answer came only because its attempt ended, as while a synchronous standby is away. One `PersistenceAttemptTimeout` more with a provider that does not return at its token. While the thread pool of the process has no free thread, a question to the store and the timers of the engine wait for one: one more attempt when the recovery ended before that question was made, since no silence begins with it, and as long as the timers have no thread | with the last word of the store or the last progress of a write | never |
| The loan of a commit that was given up | none of the engine; until the provider returns | at the end of the attempt | never |

- The recovery and a call bound each other: the end of the recovery also ends the attempt of a confirmation,
  a lookup or a removal in progress. It does not end a send, which has only the bound of its attempt.
- The end of the silence also ends a confirmation in progress. Any other call then has the bound of its attempt.
- The 1 s is the longest pause before a question. The store answers that it does not confirm, and only the
  attempt after the pause ends without a word: 1 + 5 + 30 s. After an answer in the last seconds of a recovery it
  is less: the next recovery begins at once, before its first pause, has no answer, and its end makes the master
  Faulted.
- While a synchronous standby is away PostgreSQL answers a question at once and holds back the commit that
  belongs to it. If it falls silent then, the provider says that the store does not confirm only at the end of
  that attempt, 5 s after PostgreSQL last said anything. So a master with a group whose callers were told is
  Faulted after up to 5 + 1 + 5 + 30 s, and one that nobody writes to after up to 5 + 5 + 5 + 30 s. This cannot
  add up: the next question needs a new connection that PostgreSQL has really answered.
- So a group that is no larger than one statement holds the turn at most for a first send, a
  recovery and a last send begun just before the recovery ended, whatever the driver does.
  A larger one may take longer while the store keeps taking it, and a write behind it waits
  that much longer.
- A group whose callers were told keeps the turn for as long as the store does not confirm. A write behind
  it waits at most until the current recovery ends.
- A caller's cancellation ends the first two waits and no call to the store.
- The close ends a recovery at once and waits for a send in progress, the first or a repeated
  one, until its attempt ends. It does not wait for one that was given up.

A failed checkpoint never faults the master. It is started again after a pause that
doubles from 100 ms up to `CheckpointAge`, and the failures in a row show in the local
status as `CheckpointFailures`. A publication that fails after PostgreSQL confirmed the
commit faults the master
([Q09.2](../decisions/checkpoint-and-journal.md#q09.2-postgresql-base-and-compact-journal)):
it stops serving, its checkpoint saves nothing more, and a reopen replays the journal
and shows the effect exactly once.

Sources. The kinds follow the PostgreSQL error codes (Appendix A of its documentation):
an error reported for a statement aborts its transaction, while class 08 marks a broken
connection and 57P01 an administrator ending the session, after which a COMMIT that was
sent may or may not have arrived. The PostgreSQL client documentation states the same
rule for a connection lost during COMMIT: the outcome is unknown and has to be read from
the database. The leadership number is a fencing token (Kleppmann, "How to do
distributed locking", 2016, and *Designing Data-Intensive Applications*, chapter 8):
the store checks it in every change, so a master that lost its lock cannot commit after
another took the store. Taking the leadership back only with the same number follows a
session of a coordination service that survives a lost connection within its timeout
(Burrows, "The Chubby lock service", OSDI 2006: sequencers, jeopardy and the grace
period; Hunt et al., "ZooKeeper", USENIX ATC 2010; the leases of etcd). The check at an
interval follows a leader that steps down when it cannot confirm its lease (Ongaro and
Ousterhout, Raft, 2014, and the check-quorum rule of its implementations).

This is exclusion, not election. The engine appoints no master, promotes no child and
moves no leadership; starting the master, and starting it again elsewhere, stays with
the host. Two things remain deployment matters: the leadership connection has to be a
direct session, because a proxy that pools per transaction cannot keep a session lock,
and how quickly PostgreSQL notices a dead session is a setting of the server.

## Reproducible first fixture

Use deterministic generator seed 42 and stable numeric IDs starting at 1. References
wrap into the declared target range. Text below is synthetic; no private data or
external project is needed. Index definitions are identical in both measured engines.

| Type / count | Payload and declared indexes |
| --- | --- |
| User / 100,000 | Int64 Id; Login `user-` + eight digits; Email `u` + eight digits + `@example.test`; DisplayName `User ` + eight digits; Dictionary Region from 16 values; Boolean IsActive; ordered List of three Group references. Indexes: Unique Login, non-unique Email, compound (Region, Login) |
| Group / 10,000 | Int64 Id; Name `group-` + five digits; ordered List of two Role references. Index: Name |
| Role / 1,000 | Int64 Id; Name `role-` + four digits; Set of eight Dictionary permission strings selected from 64 values. Index: Unique Name |
| Setting / 10,000 | String key `setting-` + five digits; Dictionary Section from 16 values; Name `key-` + five digits; 128-byte valid UTF-8 Value; Map of three String keys/values from 16 synthetic pairs. Index: (Section, Name) |

Default strings are Plain/UTF-8/Ordinal except explicitly Dictionary fields. Add
separate small correctness fixtures for UTF-16, IgnoreCase, malformed Unicode,
Binary, enum/Flags and every numeric/temporal width; they need not inflate the load
fixture. Include non-ASCII valid text in a deterministic 10% of settings while keeping
their encoded value length fixed. Payload generation belongs outside timed operations.

Read mix: 80% ID reads (including a fixed 5% missing keys), 15% exact declared-index
lookups and 5% leading-key/range lookups with Limit 20. Type mix is 80% User, 10%
Setting, 5% Group and 5% Role. Small reads return owned bounded values; separately
measure protected views and report their scope duration. Do not mix full enumeration
into the 1-ms small-read percentile. Reads following a dependency wait start latency
measurement after that dependency has already been applied, as accepted. The 1-ms
target is judged on the ID and exact-index reads; the range lookups are reported as
their own class against the same figure.

One write trace cycle has 40 single-root User partial assignments, eight single-root
Setting Saves, and one two-root User/Group WriteBatch: 50 logical root changes in
49 calls. Four cycles/s implement the ordinary 200 changes/s profile; 200 cycles/s
offer the 10,000 changes/s burst. Values alternate so writes are not predominantly
no-ops. Include create/delete/recreate, failure and fragmentation in separate bounded
correctness/churn traces. Report offered, completed and refused work separately. This
trace is the ordinary profile: 192 single-root calls and 4 two-root batches a second,
with no separate run of 200 single-root calls. The 50-ms target is judged on the
single-root calls; the batches are reported as their own class and inherit no
threshold. The owner confirmed both judging rules on 14 November 2026; the conditions
of a gate run are in the [performance requirements](performance-requirements.md#accepted-measurement-conditions).

The managed reference uses compact preallocated managed rows, bounded collections,
the same declared indexes/comparers and explicit dictionary-string sharing. Use
compact managed containers of the same kind as the engine's structures — a hash table
and an ordered tree — so an intentionally wasteful baseline
cannot manufacture the 25% result. Include reserved capacities and all retained
index/control/text structures on both sides. Collect runtime/process/peak metrics
separately. Record hardware, .NET/PostgreSQL versions, CPU quotas, memory limits and
network topology with results; those are execution inputs, not hidden design choices.

## Verification handoff and closure

| Former open area | Fixed implementation direction | Required release evidence |
| --- | --- | --- |
| Q07.3.6 / E04,E08 | Shared typed binding/comparison, explicit index facade; OQL deferred | Every scalar/key family, overflow/null/NaN/Unicode and composite ranges agree across access paths |
| Q08.1.3 / E07 | Framed TCP, fenced S/R capture, shared bounded RAM delivery, applied ACK, one-arena reload, fixed-position waits | Actual 5–10-process topology, bootstrap mutations/WriteBatch, gaps/duplicates/disconnect/history changes and bounded buffers |
| Q09.2 / E06 | Independent 256-byte base, transactional cursor and journal, two-transition receipt protocol | Integrated foreground/applier/cleanup/reopen failures, operation expiry, bounded storage and recovery equality |
| Q09.4 | Infrastructure restore, explicit new-history activation, offline validation | Restore to isolated target, rejected damaged/incompatible target, child full reload |
| Q10.1 | Accepted synthetic profile and targets; deployment fixture/hardware recorded by benchmark owner | Reproducible same-data managed comparison, ordinary and burst workloads; no substitution of prototype timings |
| Q13 / E06,E08 | Complete/partial commands, duplicate rules, bound revisions, terminal receipts/no-op accounting | Typed/dynamic facade and wire agree; cancellation/unknown/retry never duplicates effects |
| Q14 | Explicit reservations and settings above; failure before commit or stopped instance after publication failure | Exhaust each budget, drain protected readers, no post-cancel queued execution or unbounded wait |
| Q16 / E01,E02,E05 | Concrete headers/descriptors, chunk/hash layouts, schema/version metadata, independent base | Binary round trips for every type; malformed input rejection; ownership/reference-count audits |
| Q17 / E01,E03 | Class free lists, protected root lifetimes and bounded compaction and shrink | Constant-live-set churn, delete and reinsert, relocation of root-owned data and shared text, unchanged index results and no uncontrolled retained growth |

**These nine areas have an implementation baseline, and Unique indexes are accepted
for the core milestone. No unresolved architecture selection currently blocks
planning of the first production engine milestone.** Remaining work is
implementation and verification with explicit owners and gates. Source/file organization, method names and measured tuning
do not require another architecture vote. A discovered contradiction or failed gate
must be reported and fixed; specification closure is not permission to conceal it.

The receiving agent can now plan the milestone and technical sprints against this
contract. It must preserve the tested mechanism boundaries and schedule the missing
integrated evidence before production. This document intentionally does not assign
sprints, estimate dates, or declare a production release ready.


## Consumer compatibility check

**Historical context, not a constraint on the engine.** This section preserves the
consumer review that helped identify missing guarantees during design. The owner
confirmed during the documentation transfer that Identity must adapt to the accepted
engine decisions. Its working draft does not narrow this milestone or reopen index,
Unique-index or atomic multi-type WriteBatch support. The Identity work document was
updated to this boundary on 14 November 2026; the engine planner starts from the
contract above.

The requirement descriptions below refer to the draft reviewed at that time, not a
claim about the latest Identity implementation or plan. Keep the reasoning available
without treating the older model, feature selection or workaround as a current
integration mandate.

Reviewed the implementation repository's `docs/work/epic-1-core.md` (now `docs/work/epic-1/`) and
`docs/work/epic-2-identity-storage.md` (later `docs/work/epic-2/`, removed when the epic closed; its design is now in
[the stores of ASP.NET Core Identity](identity-stores.md)) on 14 November 2026, read-only. Epic 2 described
an ASP.NET Core Identity store. Its requirements are consumer evidence, not automatic
authorization to change accepted engine contracts.

| Consumer requirement | Engine baseline / decision boundary |
| --- | --- |
| R1: unique normalized user/role names, including concurrent creation | **Accepted and specified:** [explicit Unique indexes](../decisions/unique-indexes.md) on scalar/composite keys; master validates final state before effects commit, skips keys containing null and rejects the whole operation/WriteBatch on conflict. Nine bounded Arc scenarios passed; integrated engine verification remains required |
| R2: non-unique field lookup | Covered by declared-index access; implementation and facade tests required |
| R3: scalar/structured collections including Binary | Covered by schema/owned collection contract; current scalar-only facade must be extended |
| R4: collection-member search | Consumer marks this Should and permits explicit enumeration initially. Native multi-value indexes are outside this milestone; measure fallback before enabling external-login/passkey scale claims |
| R5: inherited .NET properties | Binding must include eligible public inherited properties without duplicating metadata; a small facade test is required |
| R6: package/app schema ownership | Core accepts one complete compiled schema. The minimal integration supplies an application-owned schema/template and validates required package fields at startup. Runtime fragment merging is not required by the core; the package planner owns its registration/template API |
| R7: durability | Mandatory first-milestone PostgreSQL path |
| R8: optimistic concurrency | Accepted expected-revision check, and a version field on the entity that a replace and a delete given the entity check; adapter maps conflicts to its domain error |
| R9: String/Guid keys and nullable time/Binary fields | Accepted type catalog; no auto-generated integer IDs required |
| R10: several databases in DI, each under a registration key | Independent engine instances; the facade/host owns the registration keys, with no shared partition abstraction |
| R11: enumeration for administrative queries | Budgeted .NET enumeration is included; a live pass is not a database snapshot; adapter must expose limits/failures honestly |
| R12: child writes and inter-request consistency | Engine position contract is included. The host propagates response/request positions through request context; a request-scoped store alone does not preserve a dependency across HTTP requests |

External-login integration has an additional modeling obligation: the reference
Identity EF model makes `(LoginProvider, ProviderKey)` a primary key, and passkeys
have a global credential key. This can be seen in the [official .NET 10 model](https://github.com/dotnet/aspnetcore/blob/v10.0.0/src/Identity/EntityFrameworkCore/src/IdentityUserContext.cs).
A collection scan followed by an independent user Save cannot enforce those global
constraints under concurrency. If those features are enabled, use adapter-owned
scalar lookup/claim entities with an explicit unique composite index, and update
the owning user plus its claims in one existing WriteBatch. For binary credentials,
an exact canonical Base64 encoding can provide a String claim key while retaining
Binary data; do not assume a collision-free truncated hash.

This is a concrete integration path using already accepted core features, not a
requirement for native multi-valued indexes. The consumer's proposed "only one user
entity per mutation" model must be reconciled accordingly by its planner. Recheck
the ownership/revision of a claim before acting on a live user read; no referential
integrity or multi-call snapshot is implied. Configure supported user/claim counts
to fit a complete batch; do not split an atomic delete into acknowledged partial
success. Consumer tests must cover duplicate credential claims and concurrent removal.

Passkey feature selection, package template composition details, request-context
middleware and administrative query behavior are adapter planning work. They do not
require OQL, general joins, external transactions or lazy schema migration in core.
If that consumer scope changes to require an unsupported guarantee, reopen that
specific decision rather than silently weakening it or declaring every future
capability a first-milestone blocker.
