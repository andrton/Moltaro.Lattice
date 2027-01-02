# Physical storage and maintenance

**Current implementation baseline.** The [milestone 1 contract](milestone-1-engine-contract.md)
specifies allocation, compaction, reconnect and backup. The
[arena protocol](arena-protocol.md) describes automatic maintenance on the
MemoryOnly engine. This document owns the diagnostics and maintenance scope (Q18)
and records earlier design considerations.

**Requirements recorded on 12 November 2026.** The design requires an explicit
physical-storage design, bounded memory growth over a long process lifetime,
a fragmentation/reclamation policy, and useful administration/maintenance facilities.
Q18 now selects DI-registered diagnostics and a library-owned HTTP module mounted
in the application for the first release, without a CLI or GUI. A polished visual
interface remains a later product goal. Backup and restore must be covered by the
architecture; exact algorithms and remaining operation scope are separate work.

[Architecture](index.html) · [Question register](questions.md) · [Accepted arena backing](../decisions/physical-storage.md#q16-physical-storage-and-layout)

## Accepted foundation and open choices

The MemoryOnly engine uses explicitly allocated native segments with managed
.NET control structures. It supports protected views, owned result copies, key
references and shared text references with delayed safe reclamation. Durable
persistence remains a separate implementation.

| Owner | Decision scope | Existing engineering owner |
| --- | --- | --- |
| Q16 | Native backing, record-oriented fixed fields with separate variable payloads, relative segment/offset addressing, chunked large values and database-owned active segments with a common bounded empty reserve and stable root control entries in managed arrays of structs, targeted partial preparation/post-commit publication and full Save replacement without diff accepted; compact entry layout, sizes/thresholds, exact encoding, collection internals and detailed copy boundaries remain open | E01; E04/E05 for indexes/schema layout |
| Q17 | Size-class reuse, bounded compaction, empty-segment reserve and release, and automatic collection shrink are implemented in MemoryOnly | E01/E02/E03. Q14 covers instance memory pressure. |
| Q09.4 | PostgreSQL-native Durable backup and infrastructure-owned execution, without Lattice API launch commands; isolated replacement restore with former storage preserved until verification and one arena, plus new history/full child reload accepted. Same-history Durable restart preserves identity. Deployment procedure/objectives and activation/validation details remain work | E06/E07; Q09.1/Q09.2 supply durability and journal contracts |
| Q09.5 | Accepted v1 selection at instance open time: Durable default or explicit MemoryOnly | E06/E07; Q08.1.3 supplies resume/reload rules and Q15 the configured endpoint/lifecycle contract |
| Q09.6 | PostgreSQL accepted as the first Durable backend; public provider contract, SQL Server after the first release, engine-owned format and recovery; production format/provider implementation remains engineering work | E06; Q09.1/Q09.2 commit/recovery rules and Q09.4 restore validation |
| Q18 | First-release scope accepted: diagnostic DI services and library-owned HTTP endpoints under a host-selected prefix; local/master status through a child. Automatic maintenance remains; manual maintenance commands, CLI/GUI and backup/restore launch commands are outside v1 | Host integration and E07 internal request/reply transport; engine-owned status collection |
| Q19 | Accepted: schema index definitions and local construction on every node; no physical index images persisted/transferred in v1 | E04/E06/E07: bounded builders and startup measurements; Q10.1 supplies full-readiness targets |

Q16 accepts [explicit allocation with separate persistence](../decisions/physical-storage.md#q16-physical-storage-and-layout)
and [record-oriented fixed fields with separate variable payloads](../decisions/physical-storage.md#record-oriented-layout-with-separate-variable-payloads).
[Relative segment/offset addressing](../decisions/physical-storage.md#relative-block-addressing)
is now accepted, with safe owner/index locator updates on movement.
[Automatic incremental compaction](../decisions/allocation-and-compaction.md#automatic-incremental-compaction)
and [chunked large-payload storage](../decisions/physical-storage.md#large-payloads-in-bounded-chunks)
are accepted, as is [empty-segment retention and release](../decisions/allocation-and-compaction.md#empty-segment-retention-and-release).
[Master memory admission](../decisions/write-admission.md#master-writes-under-memory-pressure),
[child memory-pressure handling](../decisions/write-admission.md#child-replica-memory-pressure)
and [automatic collection shrink](../decisions/allocation-and-compaction.md#automatic-shrinking-of-unused-collection-capacity)
are accepted, as are [Durable backup responsibility](../decisions/backup-and-restore.md#durable-backup-responsibility)
and [isolated replacement restore](../decisions/backup-and-restore.md#restore-destination).
[New history and full child reload after restore](../decisions/backup-and-restore.md#replica-history-after-restore)
are also accepted. [Q15](../decisions/replication-and-hosting.md#q15-configured-master-and-child-connection)
accepts a configured master URL and environment-owned lifecycle, without fault-tolerance orchestration.
[Size classes and reusable slots](../decisions/allocation-and-compaction.md#q17-allocation-and-fragmentation-lifecycle)
are accepted for small/medium allocations, with a separate large-allocation path.
The [arena protocol](arena-protocol.md#reclamation-and-relocation) records current
selection and reclamation bounds. Broader instance memory accounting and admission
follow Q14.
MemoryCopy is a copy operation, not a competing allocator or persistence model.
Both allocated and mapped arenas may need copying, handles, allocation metadata,
index maintenance and reclamation. Native storage does not mean one allocation
per object; a mapped file does not defragment stored documents automatically.

[Q19](../decisions/index-lifecycle.md) accepts schema index definitions and local
physical index construction on every node before readiness. V1 excludes saved or
transferred physical Lattice index images. Continuous index maintenance remains
required after startup; builder memory and complete readiness time need measurement.

[Q09.5](../decisions/persistence-modes.md#q09.5-how-is-persistence-mode-selected) accepts
Durable by default or explicit MemoryOnly, selected when opening a local instance
and fixed for its lifetime in v1. MemoryOnly omits engine-managed persistence,
including schema/index files and disk WAL/checkpoints, while retaining the same
arena and record semantics. Allocator reclamation and bounded replication/query
memory remain necessary. What a child does after a loss is
[decided and built](../decisions/replication-and-hosting.md#q08.1.3-how-does-a-replica-recover-after-falling-behind);
[Q09.1](../decisions/write-acknowledgment.md#q09.1-when-does-a-durable-write-succeed)
now requires reliable storage acknowledgment before Durable write success.

[Q09.6](../decisions/persistence-backends.md#q09.6-durable-storage-backends) accepts
PostgreSQL as the first Durable backend. [Q09.2](../decisions/checkpoint-and-journal.md#q09.2-postgresql-base-and-compact-journal)
accepts a compact PostgreSQL journal and recoverable saved state, maintained by
background application with coalescing and atomic saved-data/position commits. This is
the engine's representation, which every provider stores, and no journal mandate for
MemoryOnly. Automatic size/age triggers and a hard retained-journal limit with
write refusal, a 256-byte baseline saved unit and short bounded application batches
with immediate catch-up are accepted. Transient applier failures permit healthy
journal appends within budget and paced retries inside the master process. Detailed
failure classification, numerical limits and retained consumers remain open; exact encoding, SQL layout and provider implementation are E06 work. Managed backup/restore and
deployment must still be validated alongside
latency, startup and resource use. The engine owns coherent capture, format
compatibility and recovery from a restored store. A later file backend has no
selected delivery date; MemoryOnly remains independent of SQL persistence.

## Allocation and fragmentation (Q17)

**Resource priority as of 12 November 2026:** RAM efficiency and bounded memory
growth matter more than minimizing allocated disk space. Periodic disk compaction
may run with Lattice stopped or in a maintenance pause. Online disk shrinking is
not a v1 requirement. This permits maintenance downtime for disk packing; it does
not select a backup/replica capture algorithm or pause duration. Normal saved-state
maintenance now uses the accepted background application method.

Space reclamation/packing and byte compression are different operations; no new
compression codec is selected. For PostgreSQL, ordinary vacuum keeps obsolete SQL
space reusable. Returning that space to the OS can require a heavier rewrite;
VACUUM FULL requires extra disk and an exclusive table lock while PostgreSQL itself
is running. Lattice can be offline for that operation. See the
[PostgreSQL VACUUM reference](https://www.postgresql.org/docs/current/sql-vacuum.html).
Relaxed disk packing does not remove normal PostgreSQL maintenance or the need
to bound required journal retention and recovery time.

A growing string or collection can outgrow its current block; deletion leaves
free space; rounded allocation sizes create slack; a few live blocks can keep a
large segment occupied. Retired blocks awaiting readers/checkpoints are different
from immediately reusable holes. Dictionary entries, owned children, indexes and
allocator metadata all need explicit lifetime owners.

The required outcome is bounded engine-owned growth for bounded live data and
bounded concurrent work. Repeated updates must not require an operator to restart
the process periodically merely to recover abandoned space. Exact steady-state
headroom, transient peak limits and pressure behavior still need decisions.
Legitimate increases in live data, declared indexes or retained caller copies are
not fragmentation and must not be hidden by a misleading memory ratio.

The [accepted allocation policy](../decisions/allocation-and-compaction.md#q17-allocation-and-fragmentation-lifecycle)
uses size-class slots for small/medium blocks and a separate large-allocation path.
[Automatic incremental compaction](../decisions/allocation-and-compaction.md#automatic-incremental-compaction)
now uses bounded steps coordinated with the publishing thread of each node, without a
second full arena. Region/class counters track live, retained-retired, reserved and
reusable slots; expected useful reclamation, compatible destinations and workspace
trigger work with separate start/stop conditions. Relocation preserves readers,
physical locators and enumeration. CLR GC does not compact native database records.
[The arena protocol](arena-protocol.md#reclamation-and-relocation) describes the
implemented work limits, the start threshold, the relocation workspace and
publication. Large strings and collections use bounded chunks, with small payloads
contiguous. The default arena keeps one completely empty segment for reuse. Excess
segments with no retained users or reservations return to the native allocator.
Availability metadata avoids a scan of all segments on ordinary allocation.
Automatic collection shrink returns the lookup spares outside the active probe range,
which only the publishing thread uses, while preserving values, List order and
revisions. Foreground memory admission, additional sparse-segment triggers and
persistent storage retain their separate design decisions.

The following questions recorded the original allocation study. Implementation
bounds and mechanisms are in the arena protocol:

- Which numerical class sizes, region/segment sizes and large-allocation threshold
  meet the workload? Which chunk/directory sizes and structures fit large payloads?
  Which numerical reserve/timing budgets fit empty-segment reuse and release?
  How are live allocation slack, retired child/collection blocks and dictionary
  entries reclaimed within their lifetime rules?
- Which numerical start/stop thresholds and minimum reclamation benefit justify
  a step? Define cadence, fairness and bounded deferral when busy roots or retainers
  prevent progress. The incremental mode is accepted; numerical defaults are not.
- What temporary headroom, CPU work and maximum read/write interruption may one
  compaction step consume? A second full-size arena is not a free default.
- Which handles/offsets/index entries must change during relocation, and how is the
  new location published without invalidating an active protected view?
- How do checkpoint capture, replica transfer and delayed readers retain old data,
  and what happens when those users prevent reclaiming within the memory budget?
  Never free referenced storage to make a pressure metric look healthy.
- Define exact safe-detachment and address-reuse mechanics for the accepted
  empty-segment reserve/release policy. Reusing capacity, releasing native allocations,
  reducing resident memory and shrinking a persistent file are separate outcomes
  and need separate measurements.
- How are interruption, shutdown and recovery handled during movement? Recovery
  and replication must not interpret a half-published relocation as valid data.

A candidate lifecycle to investigate is allocate → publish → retire → reclaim →
reuse, with relocation/empty-segment release when fragmentation justifies it.
The current engine uses size-class reuse, bounded incremental maintenance, chunked
payloads, a limited empty-segment reserve and automatic collection shrink.

## Memory accounting and evidence

The measurement program runs the same fixed-volume workload on a master and a
TCP child with either maintenance setting. From `src` use `storage-churn
development` or `storage-churn-off development` with the Release
`Moltaro.Lattice.Measurements` project. The output under `.local/measurements`
includes the authored trace and complete turn records. It reports public read
latency, native capacity and admitted step time alongside all-attempt timing.
Initial, peak and final native grants come from the allocator. The logical
volume is checked using the public values, separately from native allocation
classes and managed metadata.

The eventual control surface should distinguish live payload, index/dictionary
metadata, immediately reusable free space, allocation slack, retired/pinned data,
segment capacity and temporary operation buffers. OS resident memory and virtual
address reservations are additional observations, not synonyms for live payload.
Categories must be defined without double-counting; thresholds remain Q14/Q17 work.
MemoryOnly enforces peak preparation and publication capacity in one instance budget,
which [the memory budget](#the-memory-budget) below describes. A child
reports its current pressure through [local status](#status-observations-and-failures).
The [engine contract](milestone-1-engine-contract.md#initial-bounded-settings)
defines the accounting boundary.

By the owner's decision of 15 November 2026 an entity has no size limit of its own, and the
[configurable root-size cap](../decisions/write-admission.md#configurable-root-object-size-limit)
accepted before it is superseded. What bounds an entity is the instance-wide peak-memory
reservation: account for it before commit.

Evidence must include long-lived insert/update/delete churn with a bounded live
set, varying string/collection sizes, hot/cold records and mixed allocation sizes.
After warm-up, capacity should stabilize within the agreed bounds or report the
defined pressure condition. Include delete-heavy phases and verify both reuse and,
where required, release of empty segments; a fast allocation loop proves neither.

Measure peak engine bytes, retained versus reusable memory, bytes moved, read/write
tail latency and reclamation delay. Include active readers and checkpoint/transfer
retention. Compare correctness and steady-state memory, not only operations/second.
These are required evidence dimensions, not a load test being started now or
numerical acceptance thresholds already chosen.

## The memory budget

A MemoryOnly instance admits its work against one budget, its memory limit (by default
half of the memory available to the process; see the
[engine contract](milestone-1-engine-contract.md#initial-bounded-settings)). The budget
guarantees two things: a write that does not fit is refused before it has any effect,
and a Ready child at the limit pauses and keeps its reads. It is not an exact cap of the
memory of the process: it charges memory by structure, exactly where memory grows with
the data and by fixed estimates elsewhere.

The budget is one counter of charged bytes (`Storage/Budgeting/MemoryBudget` in the
engine). A reservation is a compare-and-swap that never passes the limit, a release an
interlocked subtraction; neither takes a lock, except a waiter for memory — a child, or on a
master the oldest load that waits — and a release that has such a waiter to wake. Every
instance has one; a structure made alone in a test has an unlimited one.

**The budget of a load.** A child can load its database again in the same instance
([engine contract](milestone-1-engine-contract.md#loading-again)), and nothing charged for the
old load may stay. So each load of a child has a budget of its own (`MemoryBudget.ForLoad`),
which every structure of the load charges, and each of these charges is one of the instance's
budget too. Closing it at the end of the load gives back in one step whatever it still holds,
also what no structure releases by itself. The limit, the reserve for one delete, the wait for
memory and the pieces a child keeps idle belong to the instance, and so do the charges that
outlive a load or belong to no load: the input of a batch, a forwarded request, the buffers of
a connection. A master has one load for its life and charges the budget of the instance
directly. A child pays a second interlocked change for each reservation and each release.

**What is charged, and when.**

- *Native segments*, at their grant, with their managed metadata — the segment object and
  its arrays of regions and slot bitmaps — and the empty reserve; released when a segment
  is returned to the allocator. A block inside a charged segment, a root or a node of a
  secondary index, is not charged again.
- *The managed structures that grow with the data*: the root pages, the tables and
  overflow buckets of the primary indexes, the arrays of the text table, the collection
  tails, the retirement queue, the publication scratch, a child's key set, and the buffers
  of a load in transfer. Each is charged by the bytes
  of its backing array — a header of 24 bytes and the elements, rounded up to 8 bytes —
  when it grows: the new array is reserved before it is allocated, and the old one is
  released once it is dropped, or, for a generation a reader may still hold, once the
  reads that could hold it have left: the replaced table of a primary index when its
  retirement is freed, and the other arrays released after the reads (below). A growth
  therefore holds both arrays for a moment, and a structure keeps the capacity it
  reached: a page, a leaf or an array that grew for a write that is then refused or
  cancelled stays with its structure, charged, for the next write, until the structure
  lets it go by its own rule: the bounded maintenance that trims the leaves and pages of
  the text table, the trim of the retirement queue, of a map of the collection tails and
  of the store of the arrays released after the reads once it is empty again, or, for the
  publication scratch and a child's key set above `ChangePublisher.KeptRoom`, the next
  publication on a master and the end of the attempt on a child, or, for the buffer in which
  a child collects a transaction of several frames, the rule of Assembly in
  [the engine contract](milestone-1-engine-contract.md). A structure with no such
  rule, such as the table of a primary index or the pages of the root table, keeps it.
  The two buffers of a connection, the bytes it receives and the frames it sends, are
  charged by their arrays in the same way, but once, and they never grow: a child's when
  it connects, and a master's at the turn of its child, which reserves them with the rest
  of its load; until then a connection on a master holds buffers of one frame of the
  handshake, not charged. A frame that would not fit is refused as a defect of its sender, and
  nothing of it is charged. The frames a connection sends at once are at most an Applied
  and the largest frame, which a child's sender adds before one send, and a sender that
  collects frames, the delivery of a master and its load, sends what waits before it adds
  a frame that would not fit. So a full budget never ends a live connection.
  The fixed owner objects of the structures are covered by the headroom; an object for
  each piece of a structure, a leaf or a branch of the text table or a piece of a
  transfer, is not charged by itself, only by its arrays. This is the one rule of
  accounting; the comments of the engine say what each structure charges and point here.
- *The root image of an ordinary write*: one workspace of the arena, charged at its size
  and grown under the writes lock when a wider root is written. A write whose image fits
  allocates none.
- *The scratch of each secondary index*: two arrays of its widest entry, the entry a write
  builds and the separator of a split, charged when the index opens and kept while it is
  open. Their length follows the schema, up to the widest entry a node holds, so no fixed
  part of the headroom covers them.
- *The import of a master*: the scratch that checks and places the roots a child forwards
  and the members of a batch, charged when the master opens and kept while it is open, so
  that placing a root takes no memory for it: 147,456 bytes, and, when the largest root of
  the schema has descriptors, 24 bytes and 8 for each of them. A child, which places no such
  root, holds none.
- *The index of waiting writes*: the hash set of active entity keys is charged
  by its allocated array. It holds a write reference and member number for
  each distinct key. The last departure releases the array. The coordinator
  also releases it under [memory pressure](write-path.md#the-order-of-writes-to-one-entity).
  The write record holds its queue links. A batch's per-member estimate covers
  its additional links and the sorted claims kept while waiting for publication.
- *A write unit*: an ordinary write, a batch, a child transaction, a write a child forwards
  and the request it arrives as on the master. Every unit reserves one estimate by one
  rule: `BatchInputCharge.PerUnitBytes` (2,048 bytes) once, the base of the unit;
  `BatchInputCharge.PerMemberBytes` (1,664 bytes) for each member; and the lengths of what
  the unit holds of its input — the encoded root of a member of a batch, the encoded
  commands of a partial update and, on a child, the encoded request of a write it forwards.
  On a 64-bit runtime, add the retained composite key's 144-byte box and,
  above four parts, an array of 24 bytes plus 32 per part. Count
  independently retained text by its UTF-16 size with header and
  alignment, once for each part. This is a conservative estimate
  even when two parts share the same string.

  An ordinary local insert already holds the supplied strings among
  its input values. Count only the box and any owned array there.
  For a replacement or upsert also count each String part compared
  without case. The write may have to keep the supplied spelling for
  a unique refusal while placing the stored one in the root. This
  estimate can refuse a write for memory even if the spelling turns
  out to be identical. An ordinary local delete
  borrows the immutable input, including a wide array. The fixed box
  fits within the existing member estimate. This keeps the reserve
  for one delete usable when the budget is full.

  Both constants are measured on the reference fixture and
  stated beside them: the base is the most a unit of one member costs beyond its member
  across both nodes, a batch of one member a child forwards, at most 2,964 bytes measured
  less the original 1,280-byte member allowance. With write identity and receipts,
  a partial write allocated 1,444 bytes beside its command on average. When each
  unit reserves, and until when:
  - a batch, when a member is added, after every check of the addition and after the
    snapshot it builds: the encoded length and `PerMemberBytes`, and with the first member
    also `PerUnitBytes` and `PerBuilderBytes` (640 bytes), the objects of the builder.
    Before submission, disposal returns the entire charge immediately. If the caller
    abandons the batch without disposal, the finalizer of `BatchInputCharge` returns it.
    After submission only the write returns the charge, once, at the end of execution.
    On a child this happens at the reply or forwarding failure, before any wait for
    local application, but for the encoded roots: the request refers to them and does not
    copy them, so their charge passes to the request and is returned when the request is
    released, once both its send and its reply have ended. A snapshot longer than one piece of a transfer
    (64 KiB) is held in pieces, which keep it off the large object heap and charge nothing
    of their own: its encoded length is charged here. A batch committed on a child also
    reserves the rest of its request, the encoded body beside the roots, once it is encoded
    and before it is sent, with the arrays the request keeps for each member until it is
    released: its references to the roots, 40 bytes each in chunks of 2,048 that keep them
    off the large object heap, and the entity types of the members, 8 bytes each. This
    charge follows the encoded body as for a single write. If any
    member can claim a unique value, the child also reserves one
    array of attempted keys, 24 bytes plus 8 per operation. It
    reuses the normalized keys charged to the builder. For scalar
    String keys that remain until reply, add their text here, since
    the builder has no separate charge for them.
  - an ordinary write, at its first preparation inside the coordinator, until it ends; the
    record of the outcomes of the commands of an update, which its receipt or, on a
    durable master, its attempt keeps, is made then too, after its admission;
  - a child transaction, when an attempt starts, counting its members by the number of
    effects its header states, until the attempt ends;
  - a forwarded request on the master, as an ordinary write, with two charges taken earlier:
    the receiver charges a batch for the members its head announces, `PerUnitBytes` and
    `PerMemberBytes` each, right after the head, and an update for the array of its decoded
    commands before it registers; both pass to the record of the write with its pieces
    ([the requests of a child on the master](milestone-1-engine-contract.md#the-requests-of-a-child-on-the-master)).
    The receiver computes the rest of the estimate and reserves nothing more, and the
    coordinator reserves it at the first preparation, until the write ends;
  - the reply of a forwarded request on the master, once the request is registered and before
    its write is admitted, until the reply is among the frames to send: two of its places in the
    queue of the connection, which doubles as it grows (288 bytes), and for updates an array of
    one bit for each command. It is taken out of what the request holds already, or, when that
    is less, out of the estimate of the write, or, when the budget has no room for that, it is
    the little the request holds. A status request reserves its two places when its reply is
    recorded. At a full budget the reply of a status request or a single delete read in place is
    uncharged, and so is the refusal of a request the receiver itself refuses for memory or gives
    up; a connection owes at most two such replies at a time ([a pause of the
    reading](milestone-1-engine-contract.md#the-requests-of-a-child-on-the-master));
  - a single write on a child, before its request is encoded, and the encoded length of
    the request, which holds the root once more, once it is encoded and before it is sent;
    a write able to claim a unique value also keeps one attempted
    key. The estimate includes its scalar box, text, or composite
    key and returns when the reply or failure is reported. The encoded
    body stays charged until both the outcome and the send have settled.
    An early refusal can reach the caller while the sender still owns that
    body. A request the budget cannot hold is refused with `WriteRejected`
    and `Memory` before sending anything.

  Their values are charged where they land: in the root image, in the native blocks, and,
  for a transaction or a forwarded request, in the connection buffers that carry it.
- *The headroom*, when the parts are made: at open on a master, once; on a child the part of
  the instance once, when the schema arrives with its first load, and the part of the data
  with each load.

Not charged: the owner objects of the structures and of their pieces (their arrays are),
the working objects of a write under its estimate — edits, claims, decoded commands (but
those of an update forwarded to the master) and keys, the key set of a batch, the
registration of a forwarded call —, an uncharged reply (above), the exception of a refusal
and the encoded body of a reply while the sender frames it,
application memory and garbage awaiting collection, the workspace of an enumeration,
which the read budget bounds, and a master's shared delivery history. The
[delivery policy](milestone-1-engine-contract.md#the-tail-of-the-children)
bounds that history separately. Report encoded changes, block capacity
and metadata capacity independently.

**The arrays released after the reads.** An array that a read may still hold, which its
structure replaced by a copy or dropped, keeps its charge until no read that could hold it
is inside: a directory grown by a larger copy — the segments of the arena, the pages of the
root table, the overflow pages of a primary index —, a leaf of the locator of the text
table, replaced by a copy when its text IDs outgrow it or fall to a quarter of it or dropped
when they are all gone, and a branch of the pages of that locator that a change drops. A
branch the root of those pages collapses past keeps its first child, so that a read walking
the old root still finds its page; such a read reaches every branch the collapse dropped,
one for each level, so all of them wait, while the leaf below them is the one the root now
holds, which stays. The structure hands each array to the budget
(`MemoryBudget.ReleaseAfterReads`). The retirement tags it with the current epoch at the
publication after the change, or at the next look when no publication follows, counts it
from then on toward the next look as a thing retired, with its bytes, and releases it
once, when the reads of that epoch have left
([deferred reclamation](arena-protocol.md#deferred-reclamation-16-november-2026)). The
budget keeps the arrays first in, first out, as the retirement queue keeps what it
retired: a tag touches only the arrays handed over since the last one, a release takes
from the oldest while its epoch is safe, and the periodic maintenance counts each array it
releases as one unit of its bounded work. Room for the arrays is made in a store before the
structure changes, so the change cannot fail halfway. The store is charged by its bytes, and
a release that leaves it empty gives it back with its charge, so that one large write leaves
nothing behind it; so do a look and a maintenance step that find it holding only room made
for a change that then handed nothing over, and so does the close.

Both rings count the places already in use before adding a request. The retirement
queue also counts reservations for unpublished changes. A total above
`Array.MaxLength` gets the ordinary memory refusal before the change. Only the
growth step can stop at that ceiling. The array store doubles from four until
the request fits.

Only what a read could reach waits. A read resolves a text ID only from a published root
or entry of an index, and the texts they name are published first, so a leaf made on a
page that had none, and its copies until a text of that page is published, are released
at once. Freeing a text gives its ID back and keeps its leaf, even an emptied one, because
freeing allocates nothing and cannot be refused; the bounded maintenance trims or drops
that leaf later. A leaf grows to the smallest power of two its IDs fit, and the maintenance
halves it only once its IDs fall to a quarter of it, as a dynamic table contracts (Cormen
et al., *Introduction to Algorithms*, section 17.4): between the two its capacity stays, so
that IDs taken and given back around a power of two do not copy it back and forth between
two sizes. IDs that fell further before the maintenance came to their leaf get in one copy the
leaf that halving at each quarter would have left, with room for twice the smallest power of
two they fit; a leaf of one ID that grew therefore keeps room for two. The pages of the
bucket sets and of the writer entries of the text table are walked only by the thread that
holds the lock of the writes, so their dropped branches are released at once. The headroom
holds nothing for any of this.

**The headroom.** The small fixed bookkeeping that the budget does not charge object by
object — the fixed owner objects of the structures, weak references, fixed directories, the
headers of each entity type and each index — is covered by a headroom computed from the
schema and the options (`Engine/Headroom`), with the bytes of the leaderships of the store:

| Part | Bytes |
| --- | ---: |
| Every instance | 7,168 |
| The slots of the protection of reads | 24 + 128 × the slots |
| Each entity type | 1,024 |
| Each index: the primary index of each entity type and each secondary index | 1,344 |
| A child | 19,456 |
| The advisory lock directory on a master | 6,168 |
| A master that listens for children | 3,584 |
| The leaderships of the store, on a Durable master and its children | 24 + 16 × (1 + their number), 16,040 at most |
| The reserve for one delete, on a master | computed from the schema (below) |
| The reserve for one delete, on a child | 69,244 |

Only a master holds the 32 advisory lock segments. Their reference array takes
24 + 32 × 8 = 280 bytes. An empty segment with its gate and dictionary allocated
152 bytes on Windows x64 with .NET 10.0.16. The budget allows 184 bytes per segment
(21 % above that measurement), for 280 + 32 × 184 = 6,168 bytes in all.
This fixed part covers no live names, handles or waiters.

For a remote acquisition each end reserves 2,048 bytes plus the UTF-16
name. The master reserves two replies of 96 bytes each, so that a full
budget still allows cancellation and release. A refusal that cannot
reserve its own reply waits for the sender to take it before the receiver
admits more work. This wait has the connection deadline. Large sparse
tables and queues shrink as requests leave.

On the master, a forwarded write reserves 512 bytes with its last piece
to track settlement. This charge can outlive the input when a retry
stops waiting before the original settles. A single delete read in place
still requires no piece. Repeated joins of the same unfinished original
share one observer within each group. Releases share a completion until
the next registration. Groups complete in order, even when individual
writes settle out of order. Each connection can keep one empty group
for its next write. A group that issued a completion task is never reused.

The slots of the protection of reads are an array of 128 bytes a slot, as many slots as
twice the processors, at least 128, rounded up to a power of two: their bytes depend on the
host, so they are computed with the function the protection makes its slots with, not
measured — 16,408 bytes with 128 slots. What a read may still hold of a structure that a
change replaced or dropped is charged until the reads have left (above), so the headroom
holds nothing for it, also when the schema has texts. The other figures were
measured on Windows x64 with .NET 10 as what the heap retains once an instance is open,
beside the arrays its structures report, its segment objects and the slots, as the median
of five opens between two still heaps, on the schemas of the headroom tests: one entity
type, 32 entity types, one entity type with 32 secondary indexes, and one of four entity
types with five secondary indexes and texts. Each figure is the most found in any of those
cases, the parts measured before it at their constants; each constant is 10 to 25 % above
its figure, the margin for a host that was not measured, and the constants in the code
state each figure. A child retains more for each type and index than a master, and the
parts of a type and of an index follow the child. For the schema of the reference fixture,
four entity types and six secondary indexes, the headroom with 128 slots is 79,984 bytes
on a master, of which 32,704 are the reserve for one delete, 83,568 on a master that
listens and 129,812 on a child, of which 69,244 are its reserve for one delete.

**The reserve for one delete.** A single delete, one entity in one call, is not refused for
memory, so that an application can free memory by deleting
([write admission](../decisions/write-admission.md), "Master writes under memory
pressure"). A master keeps a reserve for it in two parts, which only the last try of the
resolution of a single delete takes ([the refusal](write-path.md#the-refusal)):

- *Bytes in the headroom* that no structure takes (`DeleteDemand.BytesOf`): the
  estimate of one write, 3,712 bytes, and the growth of the queue of what is retired to the
  places a delete uses there, P = 1 + 67 for each secondary index of the entity type that
  has the most. An index over the members of a collection has a part of its own (below). While the queue grows to cover those reservations, the old
  ring and the new are charged together. Above four places the estimate covers a ring
  of 2P − 2 beside one of P − 1, with P and each capacity bounded by `Array.MaxLength`.
  Up to four places it covers one ring of four. 67 is one more than the most
  levels an index can have, 66: an inner node is never merged and splits only after c + 1
  separators arrived, its credit c at least 1, and fewer than 2^64 entries are ever inserted
  into one index. The reserve is 32,704 bytes for the reference fixture, whose User has
  three secondary indexes, and 3,928 bytes for a schema without a secondary index. The
  budget lends these bytes beyond its limit only to the publishing thread, only while that
  try runs (`MemoryBudget.OpenReserve`), so the
  charge and its peak may read above the limit by the reserve at most, while what the
  structures hold stays within the limit. The bytes count no segment, so the budget lends
  nothing to one or to the growth of the table of segments
  (`MemoryBudget.TryReserveWithinLimit`, `TryReserveAfterReadsWithinLimit`): the nodes of
  the delete take the blocks below.
- *Blocks held in the arena* (`Arena.HoldNodeBlocks`): an index node needs a slot of its
  size class, which bytes alone do not give once the arena has no free slot of the class,
  no free region and no segment it may obtain. The arena of a master holds prepared blocks
  of the size of the index nodes, two for each index of the entity type with the most
  indexes of a node size, for each size, since one remove takes at most two nodes from an
  index: six blocks of 1 KiB for the reference fixture. The open takes nothing for them:
  the first index node of their class is allocated together with all of them, which take
  free slots, regions and segments as any allocation does (`Arena.TryHoldBesideFirstNode`).
  When they cannot all be had, that node is refused as any allocation that does not fit:
  the write is refused for memory, and nothing is held. A delete copies only nodes of a
  class its indexes already use, so a class with no node yet is one no delete needs, and
  every class that has a node holds all its blocks, however the arena fills afterwards. A
  block of the class freed while the class holds fewer than its target is held in its
  place, so the held blocks fill again after a delete took them. They are prepared blocks
  in the segments the budget charged, counted in a counter of their own, `HeldBytes`, not
  in `PreparedBytes`. Only a required allocation of an index node takes one, while the
  reserve is open on its thread and the class has no free slot, before any region or
  segment, and it is then prepared for that delete. The nodes the pools of the delete took
  and did not use go back to them, never into a standing reserve, so no other write takes
  them: each publication of the delete, one for each entry it removes from an index, and its
  withdrawal give back every node above the bound of the changes still waiting
  (`Indexes.NodePool`). The delete is prepared while nothing else waits, and writes are
  published in the order of their preparation, so those are the next publications of a pool.

  A held block holds no data, but it is a prepared block and counts among the index nodes
  of its segment, so compaction never moves it and never evacuates its segment, as it
  never moves an index node. The held blocks can therefore keep as many segments from
  being emptied as there are held blocks, two for each index of the entity type with the
  most indexes of a node size, for each size: six segments for the reference fixture, when
  each of its six blocks is the last block of its segment. Moving a held block during an
  evacuation, as a block without data, is not built.

The reserve is whole again once the delete that took it has completed, which releases its
estimate, and what it retired is freed after the reads, which gives the arena back its
blocks; a later delete that needs it waits for both in its own resolution. A ring of the
queue of what is retired that grew while the reserve was open goes back to the length it had
before once a drain empties the queue, so the bytes the reserve lent to it are free again
(`RetiredQueue.ReturnLentGrowth`).

*What an index over members adds.* A delete takes one entry for each different key of the members out of
such an index, so what it needs follows the data and not the schema alone
(`Engine/Entities/DeleteDemand.cs`, the one place that counts both parts of the reserve). For each such index
the master knows the most members M an entity of the type has, equal ones too, and the most levels L its tree can
have once the prepared writes are published. A delete then takes, beside the part of the schema:

- 2 × M blocks of the node size of the index;
- M × (L + 1) places in the queue of what is retired;
- the place of each member in its collection, 4 bytes, and the record that holds them
  ([ordered index](ordered-index.md#an-index-over-the-members-of-a-collection)).

With nodes of 1 KiB and four levels that is about 2.8 KB for each member. The parts of the indexes of one entity
type add up, since a delete touches all of them; over the entity types the reserve is the largest, of the bytes
and of the blocks of each size, since a delete is of one.

An empty database holds the part of the schema alone. A write that leaves an entity with more members, or that
can take the tree to more levels, raises the reserve as the last step of its preparation, the bytes first and then the
blocks, and is refused for memory when they do not fit, with the reserve as it was. Nothing after that step
can refuse the write for memory. The reserve does not fall when the entity goes, and a write that is cancelled or
that the store fails may leave it raised. A database that opens with data counts both from what it loaded, after the build
of the indexes and before it is ready, and the open fails for memory when the reserve does not fit.

A raise while a delete still has blocks out adds the new blocks to those held and leaves the rest to come back as
they do without a raise (`Arena.TryRaiseHeld`). These blocks too can each keep a segment from being emptied, so after one
entity with many members compaction may give less back until the database is opened again.

A child keeps a reserve of its own for the single delete it forwards
(`Headroom.ChildDeleteReserveBytes`): the estimate of one write and the payload of one
frame of request, 69,244 bytes, which hold what a delete sent in one frame reserves on the
child. The budget lends them beyond its limit to that delete's reservations alone, in the
same way, and one delete holds them at a time until its request is released
(`Child.Forwarding.DeleteReserve`; [a write through a
child](milestone-1-engine-contract.md#a-write-through-a-child)).

**The balance.** At a point of rest — no write, no child transaction, no forwarded request
and no batch holding a reservation — the charge equals the native grants with their metadata, the arrays the
structures hold, those waiting for the reads and their store among them, and the headroom;
while batches or writes hold reservations it exceeds that by at
most their estimates, and it reads above the limit only while a single delete has the
reserve for one delete, by the bytes of the reserve at most. The tests of the engine check it through an inspection of what the
instance holds (`EngineDatabase.InspectHeld`). The counter of the text table
(`EngineCounters.TextTableBytes`) is its part of that charge: the arrays the text table
reports to the inspection, each at its charge, and no object; a figure of one structure of
the table is read from the arrays that structure reports, never from a formula. After close
the charge is zero and every native grant is returned.

**What a refusal returns.** A write whose reservation does not fit is refused with
`WriteRejected` and `Memory` before commit and before any effect; a new entity that finds
no addressable root slot is refused with `RootSlots`. Before it refuses, the write
coordinator frees what is retired and tries once more, then waits outside every lock for
the reads that hold retired memory, frees it and tries again. The refused attempt returns
the reservations it did not use and its estimate, its native blocks and root slots, its
root handles, the texts it added, its index reservations, its retirement places and its
loans of collection tails; installed data, revisions and position stay unchanged. The
arrays it grew stay with their structures, charged and reusable, so the next write that
needs the same growth takes no new charge for it. A segment it left empty goes to the
reserve or is returned, as any empty segment. A batch addition that does not fit reports
`WriteRejected` with `Memory` at once, keeps the earlier members and can be retried.

**The wait of a child.** A Ready child whose budget refuses a frame or a transaction keeps
it on the live connection and pauses there; reads continue at its applied position, and no
later frame or acknowledgement passes it. After the refused attempt has given back what it
prepared, the child marks itself as the waiter of the budget, which hands it a ticket, the
count of frees so far, and tries once more. Refused again, it waits for the first free
counted after its ticket — a release of bytes, or a native block or a root slot made
reusable — or at most the retry pause, and tries again, until the change applies, once and
in order. The two marks answer two races: memory freed before the mark is seen by the
attempt that follows it, and memory freed after it moves the count past the ticket. The
attempt's own rollback is not counted as a free, so the child does not wake itself. Close
and cancellation end the wait. Before Ready there is no such wait. A root, a growth or a change
that the budget refuses during a load frees what waits for its release and is tried once more.
Refused again, it ends the load: an open with `Unavailable`, a reload as
[loading again](milestone-1-engine-contract.md#loading-again) says.

On a master the load at the head of the line of memory that cannot reserve its memory at
its turn waits in the same way, with the same two marks, but with no retry pause: only a free
counted after its ticket wakes it, until the master's `OpenTimeout` from its turn, and memory
freed at that instant is not given to it. It records the bytes it needs with its mark, and a
release counts a free for it only when they then fit under the limit; a slot made reusable
counts none (`MemoryBudget.BeginRetry`). The child's wait to apply keeps every free. A load
whose copy buffer needs another piece for a large root, and is refused it under the
protection of reads, leaves the protection and waits in the same line for that piece, for an
`OpenTimeout` from the start of that wait, then copies the root again. Such a running load goes ahead of every load still waiting for the memory of
its turn, so that the loads already running go on. A piece of a request that a Ready child
forwards, which the budget refused, waits in the same line behind the running loads and
ahead of the loads waiting for their turn's memory, until its bound
([the requests of a child on the
master](milestone-1-engine-contract.md#the-requests-of-a-child-on-the-master)). The loads
and pieces behind the head wait for it to leave, so that one waiter at a time tries: the head
reads its lead and makes its attempt under the lock of the turns.

<a id="backup-and-restore-q09.4"></a>

## Backup and restore (Q09.4)

Backup is an engine correctness contract before it is a button in a console.
Define a recoverable boundary covering schema/layout metadata, data, dictionary
state and any required journal tail. Index definitions must be retained; accepted
Q19 requires rebuilding physical Lattice indexes on restore, without saved index
images. PostgreSQL's own indexes remain a separate provider concern.
A raw copy of files being mutated is not automatically a consistent database backup.

[Durable backup responsibility](../decisions/backup-and-restore.md#durable-backup-responsibility)
is accepted: PostgreSQL/deployment-native mechanisms capture/restore Durable storage;
Lattice validates and opens it, replays its required journal and builds physical
indexes before readiness. V1 introduces no Lattice-owned Durable backup archive.
The concrete PostgreSQL technique belongs to the deployment procedure. The
[accepted control boundary](#accepted-backup-and-restore-control) assigns capture and
restore execution to infrastructure, with no launch commands in the Lattice v1 API.
[Restore destination](../decisions/backup-and-restore.md#restore-destination) is accepted:
use an isolated replacement PostgreSQL target and retain former storage until the
result is verified. Stop the former writer and drain protected users, release its
arena, then load/validate restored data and rebuild indexes before readiness. This
requires a master availability gap, not a second full Lattice arena. Provider-level
preparation does not prove engine readiness; rollback after new writes needs a separate
data/recovery decision. The [accepted history policy](../decisions/backup-and-restore.md#replica-history-after-restore)
activates a fresh Lattice history before restored service readiness and fully reloads
affected child subscriptions when they detect it. Ordinary restart of the same
continuous Durable history preserves identity and remains eligible for bounded resume.
Disconnected children keep the accepted local-read contract until they detect the
new history. Exact activation mechanics remain open; the environment owns master start/stop.

The deployment procedure must define online versus paused capture, full versus
incremental capture, restore scope, retention and disk budgets. A MemoryOnly child
is not an independent Durable backup source. A checkpoint used internally for recovery
is not by itself an independently retained backup with a verified restore path.
Explicit export from a memory-only instance is a separate possible backup scope,
not automatic persistence or an already accepted feature of Q09.5.

Define artifact completeness/validation, target database/schema compatibility,
switch/history-activation mechanics and detailed failure/interruption handling within
the accepted replacement-target, new-history/full-reload and readiness contracts. Backup creation must not
claim success for a partial artifact. Verify restoration independently of the
original live process and include the time, memory and disk requirements.

No external service becomes mandatory. The delivery stage and destination adapters
are open. Online capture may need temporary retention, but that does not introduce
permanent per-update history or a public whole-query snapshot feature in v1.

## Control and maintenance tools (Q18)

**First-release scope settled on 14 November 2026:** deliver a diagnostic API through dependency
injection and ready-made HTTP endpoints, with no Lattice diagnostic CLI or GUI in
the first release. The application supplies the mounting path; Lattice owns the
endpoints, request handling and response generation. Local node status and an
on-demand master-status request through a child are required.

Local collection is available today. The following hosting and remote
request facilities are planned.

### DI diagnostics and a host-mounted HTTP module

Register the diagnostic service against the intended Lattice instance in the
application's DI container. Supply an HTTP adapter that maps the complete Lattice
diagnostic route group under a configurable base path in the application's existing
web host, for example `/internal/lattice`. The application registers/maps the module
and applies its existing access policy; it does not write diagnostic controllers,
response DTO assembly or the child-to-master forwarding logic.

The module owns its status subroutes and serializes consistent responses/errors.
Exact extension-method names, suffixes and DTO schemas remain implementation work;
the base path example is not a finalized SDK signature. The host retains its normal
ingress/listening configuration. Lattice does not start a mandatory separate web
server or require a public endpoint on the master. The core diagnostic service is
independent of HTTP and can also be called through DI in an embedded application.

| Operation | Source of the answer | Network work |
| --- | --- | --- |
| Local node status | The Lattice instance serving the request | No master request; a child reports its own readiness, memory and replication observations |
| Master status requested on a child | The configured master collects its own current diagnostic state | Lattice forwards the request and reply over the internal child/master protocol |
| Master status requested on the master | That master instance | Local collection; no self-forwarding |

The typical deployment is an application API hosting a child behind ingress, with
the master embedded in an internally reachable worker. A caller reaches both status
operations through the child-hosting API. The master answers the internal protocol
request even when no HTTP diagnostic module is mapped on its worker host. The child
does not access the master's PostgreSQL storage or infer its current state from the
replica's local memory.

### Status observations and failures

The synchronous `ILatticeDatabase.GetLocalStatus()` returns an immutable
`LatticeDatabaseStatus`. It reads scalar state without entering a read
epoch, scanning the queue or contacting the peer. Lifecycle, connection
and reason describe a compatible state. The counters may change separately.
`ObservedAtUtc` records completion. Created and Closed have no budget
figures. Opening and Faulted expose the known budget. Only Ready has a
position and a queue count. The [guide](../guide/replication.md#checking-local-status)
explains the units and how to interpret each role's observations.

A child reports a capacity pause only while waiting, including on frame
receipt. Confirmed loss displaces the pause. The first deciding cause
survives secondary teardown. A local fault takes precedence and Closed
clears the reason. The [automatic worker's failure](arena-protocol.md#reclamation-and-relocation)
is independent of the link and remains visible through close.

Future DI, HTTP and incoming internal requests will use the same collector.
Identify the responding node and role. Include the database history
and sample times where needed to interpret progress.
Metadata for readiness, memory/fragmentation, journal/background application and
replication follows the owning contracts. Exact fields, units and serialization are
engineering work, not a promise to inspect every arena object for each status call.

Local status remains inspectable while loading, reloading or disconnected when the
process and diagnostic service are running. It does not wait for full data readiness
or contact the master. Unavailable measurements must be identified rather than
reported as zero. A live master-status call has bounded waiting and cancellation;
if the master cannot be reached, return explicit unavailability/timeout rather than
presenting an old observation as a current response. Last-observed master progress
may still appear in local replica status with its historical observation context.

Reuse the [accepted progress-comparison contract](../decisions/replication-and-hosting.md):
compare only compatible histories, distinguish unknown from zero lag and do not
turn a status observation into a freshness guarantee for later data reads. Ordinary
local reads and replication must not require a successful diagnostic request.
No root/index/arena lock may be held while waiting for a forwarded response. Request
framing, correlation, scheduling and numerical limits belong to internal protocol
engineering, with bounded metadata and buffers rather than a second arena.

### Accepted backup and restore control

**Accepted on 14 November 2026 under Q09.4/Q18: option A.** PostgreSQL-native backup,
isolated replacement restore, one-arena activation, new history after restore and
full child reload remain the accepted recovery contract. Infrastructure launches
backup and restore; Lattice v1 has no API commands for launching these jobs.

**Selected: deployment-owned execution.** The operator or deployment's existing
PostgreSQL tooling performs capture and restore, stops the old master and configures
the restored target. Lattice supplies a documented, verified activation/reopen path:
validate restored inputs, deliberately activate a new history for restore, rebuild
the single arena/indexes and expose readiness or a truthful failure through its
existing diagnostics. Ordinary same-history reopen remains distinct. The exact
restore-activation signal belongs to the engine/host opening contract; do not infer
restore merely from a different connection string or silently reset every restart.

This decision adds no first-release HTTP/DI service that starts PostgreSQL backup
jobs, manages their artifacts/credentials or orchestrates replacement of the running
master. It does not remove backup/restore verification from production acceptance.
A restore exercise must recover confirmed data to the backup's boundary and verify
new-history child loading before the procedure is considered ready. Retention,
schedule and recovery objectives belong to the selected deployment procedure.

**Not selected for v1: Lattice-owned administrative orchestration.** This would provide operations
that initiate native PostgreSQL/deployment jobs and track them through completion,
failure and safe activation. This still uses the accepted PostgreSQL backup format;
it adds adapters for the deployment's backup mechanism, job lifetime/progress,
required operational access, interruption behavior and coordination with the master
host. Those capabilities are additional first-release implementation and validation.

Both choices preserve resident read paths and durable write acknowledgment. Actual
backup I/O can compete with PostgreSQL commits; neither choice promises zero impact.
A needs no Lattice backup-job queue or artifact buffers. B can use bounded control
state, but adds such coordination without an inherent read/write speed or storage
memory advantage. Both retain one Lattice arena, the availability gap during restore
activation, and separate memory/storage accounting for the external backup tools.

The decision concerns who controls the work. It does not select a PostgreSQL
backup command, cloud provider, schedule, retention count, recovery-time promise or
mandatory new service. The already accepted local/master diagnostic API remains.
Other maintenance commands are outside this particular choice.

### Accepted administrative scope

**Accepted on 14 November 2026 under Q18: option A.** Automatic bounded arena compaction,
saved-base application and cleanup, index construction during loading and controlled
replica catch-up/reload are already accepted. This choice concerns explicit operator
commands exposed through Lattice's administrative module, not whether those engine
mechanisms exist. The v1 administrative API provides diagnostics; manual maintenance
commands are deferred. This settles Q18's first-release product scope, not its implementation.

**Selected: diagnostics with automatic maintenance in the first release.** Keep
local/master status, progress and resource observations. Do not add first-release
administrative commands to force compaction/trim, rebuild indexes online, pause/resume
maintenance workers or force a replica reload. The engine follows its accepted bounded
policies; the host retains the accepted close/reopen and process lifecycle for recovery.
Backup/restore launch already belongs to infrastructure. Normal data mutations,
WriteBatch and explicit position waiting remain part of the database facade.

**Not selected for v1: manual maintenance controls.** Operator-triggered work can
be useful during diagnosis or a planned quiet period. It must reuse the existing
engine mechanisms and budgets, with explicit eligible states, coordination with
ongoing automatic work, completion/failure results and defined cancellation where
supported. A command must not bypass memory admission, safe reclamation or the
single-arena constraint. Exact operations would need a bounded scope before implementation.

Both choices perform the same necessary automatic maintenance and preserve the
accepted read/write contracts. A avoids adding operator-request scheduling and its
extra state transitions; it does not remove maintenance CPU or buffer costs. B adds
bounded control/job state and validation, with potential read/write interference when
operators request additional work; no inherent speed or storage-memory gain follows.
The tradeoff is first-release implementation complexity versus manual intervention
convenience. The first-release choice is settled; SDK/HTTP implementation and validation
remain engineering work.

### Remaining maintenance and presentation scope

A usable, attractive visual interface remains a later goal, outside the first
release. Its layout, progress reporting and contextual errors must use the same
engine-owned operations. There is no CLI deliverable selected for the first release.

The broader workflow inventory is:

| Workflow | What an operator needs to understand/control |
| --- | --- |
| Inspect storage | Live data, reusable space, fragmentation, retained data and memory/disk pressure |
| Inspect node/database state | Which data is loaded, role/readiness and replication state relevant to an operation |
| Maintain storage | Whether reclamation/compaction is needed, its expected headroom and impact, and the actual outcome |
| Create/inspect backups | Consistency boundary, progress, artifact completeness, location and validation result |
| Restore | Target, compatibility, affected-data availability, progress and successful reopen |

The engine owns operations and their allowed states; future interfaces call that
contract instead of editing native memory or database files independently. This
acceptance covers diagnostic status routing, not a generic relay for arbitrary
administrative mutations. Backup/restore launch is assigned to infrastructure.
Manual engine-maintenance controls and later visual delivery remain outside the first
release. UI code must not
become a second writer or a required dependency of embedded reads/writes.

For long operations, progress, completed/failed states and interruption semantics
must be truthful. Cancellation is exposed only with a defined safe behavior, not
as a cosmetic button. UI implementation can follow later, but the operation
boundaries and necessary state information must be considered in the engine design.
The first-release diagnostic delivery and routing are settled. Exact SDK/HTTP
contracts, protocol integration and verification remain engineering work; no runtime
diagnostic module is implemented by this documentation.
