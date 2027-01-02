# The ordered secondary index

How a declared secondary index lies in memory, how a reader walks it while the publishing
thread changes it, and what a write costs. The structure was chosen by the owner on 19
November 2026 ([index structures](../decisions/index-structures.md), the notes of that
day); the milestone contract states its rules under
[index preparation and traversal](milestone-1-engine-contract.md#index-preparation-and-traversal).
`src/Moltaro.Lattice.Engine/Storage/Ordered` holds the nodes and entries in arena memory,
`Engine/Indexes` the tree, its order and the index of an entity type,
`Engine/Entities/ChangePublisher.cs` the upkeep of every index with the data, and
`Engine/Indexes/IndexWalk.cs` with `Engine/Entities/IndexSearch.cs` and
`EntityTable.TrySearch` the search: by the full key, by the leading fields and a range on
the next, by a set of values on one field, with conditions on further indexes, in the index
order or its reverse, and in pages.
`Engine/Indexes/OwnerWalk.cs` with `EntityTable.TryTakeOwner` reads the one entity that has a
value of a unique index.
The [README](../../README.md) says what works.

[Index access](../decisions/index-access.md) · [Index lifecycle](../decisions/index-lifecycle.md) · [How reads are protected](epoch-protection.md) · [How a write is executed](write-path.md)

## What it is

A B+tree of the engine's own whose published nodes never change. A write copies each
node it changes and publishes the copy by one store of its address into the live parent,
or into the root of the tree. A reader takes no lock, checks no version and never
retries. What a write replaces is retired and freed after the reads that could reach it
have left, by the same protection of reads as every other read
([epochs](epoch-protection.md)).

The price, accepted by the owner: a write copies one node of each index it changes and
retires the old one, so retired memory grows by about one node for each index write
while a read is held, and a write beside sixteen readers costs about twice what a tree
changed in place costs. In return a reader never meets a node that is being written.
The figures are those of the prototype, `src/Prototypes/SecondaryIndexComparison`, one
run of five seconds a case; the engine measures the structure again.

## Entries and their order

An entry is the key of an entity in this index and the identity of its root entry, the
8-byte root handle. A state of an entity contributes one entry to each index over its
fields, so an entry is unique by (key, identity), and the entries of one key form a run
ordered by identity. A search finds the first entry of a key and walks its run; a range
walks from one key to another in the same order. To an index over the members of a
collection a state contributes one entry for each different key of its members
([below](#an-index-over-the-members-of-a-collection)), and an entry is unique all the same.

Entries are ordered part by part in the order of the index, each part by the comparison
of its field, and then by identity. Keys are compared by their values, never by bytes in
another order than theirs: an integer by its value, signed or unsigned at its width; a
Boolean false before true; a floating-point value by `CompareTo`, NaN first and the two
zeros equal ([queries](../decisions/queries.md), Q07.3.6); a Decimal by its value, so 1.0
and 1.00 are equal; a Guid by `CompareTo`; the temporal types by their ticks or day
numbers; text by the comparison of its field, the same in a UTF-8 and in a UTF-16
database: Ordinal by UTF-16 code units, without case by the code units of the texts
mapped through the case table of the core ([strings](../decisions/strings.md), Q46). A
null orders after every value of its part and equals another null, so a composite key
goes on to its next part. All of it is the one comparison service of the schema, which
gains the order beside its equality.

A Reference counts as one field when binding the prefix or range of a
search. Compare its parts in primary-key order with the declarations
of the target. For a nullable reference use one null marker for the
whole value. Two nulls compare equal and the next field decides. For
a present reference, copy or share each text part independently.
Resolving the target is never part of comparison. A fresh composite
reference supplied to a secondary search can cost one box of the
immutable key ([X8](../work/exceptions.md#x8-capturing-a-composite-reference)).
Reusing a key or bound adds no such box.

The comparison is chosen once for an index, when its order is made from its layout. An
index of one part that is never null and whose stored form is a signed integer of 8 bytes
— an Int64 or an Enum over one, a DateTimeOffset as its UTC ticks, a TimeOnly or a
TimeSpan as its ticks — compares that number, read where the layout places it, in the
order of the comparison service, without the loop over the parts and the comparison by
type; every other index takes the loop. A text part compared Ordinal in a UTF-8 database is
compared by its bytes where they lie, the copy in an entry or the text entry of a shared key,
against the key of a search encoded to UTF-8 once for the step: UTF-8 bytes sort as code
points, which is the order of UTF-16 code units except where, at the first byte that
differs, one text has a character of U+E000 to U+FFFF, lead byte 0xEE or 0xEF, and the
other one beyond U+FFFF, lead byte 0xF0 or above; there the order turns around, and the
comparison turns it. A key whose UTF-8 bytes take more than 256 bytes, a text after the
fifth field of a key ("The scratch of a search key", below), a text in chunks, a
comparison without case and every text of a UTF-16 database, whose little-endian bytes are
not in the order of its code units, are compared decoded, a piece of 256 code units at a
time. The check of an entry against its root, whether the root still has
the key, is that same order being zero.

Two keys can be equal and not the same bytes: a text under another case, a Decimal of
another scale. They are one key with one place in the tree; an entry holds the bytes of
its own root's value, and a write that changes only the bytes rewrites the entry at its
place in the order: its leaf is copied with the new bytes, or split when they do not fit,
as every change of a node is (see "Writes"); no published node is written.

**An entry is a hint.** A search reads the root entry each entry of its run names and
returns the entity only if the current state of its root has the searched key. So a
reader never finds an entity under a key it no longer has, whatever moment of a write it
meets, and an entity that has the key for the whole search is found, because its entry
is in the tree the whole time.

## Nodes in the arena

A node is one block of the arena, of kind `IndexNode`, with the block header of every
block. Its payload begins with an 8-byte header: the count of entries or separators, the
level (0 for a leaf), the run length of a leaf, the bytes its entries take, and the place
of the last insert into a leaf. The run length and the place are the record of a leaf
("A run inside the tree"), which only the publishing thread reads; an inner node holds
zeros there. Every address in a node is a relative address of the arena; nothing is a
pointer.

| Node | After the header |
| --- | --- |
| Leaf, fixed keys | The entries, one width each, in order |
| Leaf, keys with text | An offset of 2 bytes for each entry, then the entries in order |
| Inner, fixed keys | Count + 1 child addresses of 8 bytes, on 8-byte boundaries, then the separators |
| Inner, keys with text | The child addresses, the offsets, then the separators |

Separator *i* is a copy of an entry: every entry below child *i* is below it, every
entry below child *i* + 1 at or above it.

An entry is the identity (8 bytes), a null bitmap of one bit for each part that can be
null, and the parts in order. A fixed-width part is the bytes its root stores for it, at
its width; a null part keeps its width. A text part is one head byte: 0 to 64, a copy of
that many bytes of the stored text in the encoding of the database; 255, the length (4)
and the relative address (8) of a text entry. So, in a leaf:

| Key | Bytes for an entry | Entries in a full leaf of 1 KiB |
| --- | --- | --- |
| 4 bytes (Int32, DateOnly) | 12 | 82 |
| 8 bytes (Int64, DateTimeOffset, Float64) | 16 | 61 |
| 16 bytes (Guid, Decimal) | 24 | 41 |
| Text copied, *L* ≤ 64 bytes | 11 + *L*, the offset included | 51 at *L* = 8, 22 at 32, 13 at 64 |
| Text shared, longer than 64 bytes | 23, the offset included | 42 |

A nullable part adds one byte to an entry for up to eight of them. Random inserts leave
leaves about two thirds full: the prototype measured 18.8, 25.1 and 38.6 bytes an entry
for keys of 4, 8 and 16 bytes inserted in random order, 12.9, 17.2 and 26.5 ascending.

**The node is 1 KiB.** A node takes the size class of 1,024 bytes, the last of the
16-byte steps, so it loses no slack of a class: 992 bytes of payload. The prototype
searched at 1.90 million a second on one thread and 7.32 million on sixteen with nodes of
1 KiB, and at 2.15 and 8.26 million with nodes of 4 KiB: a difference near the tenth that
one run does not decide; in the engine on the rented machine a node of 2 KiB read at most
4 % faster beside a writer and wrote 2 to 3 % slower (20 November 2026), so the node stays
at 1 KiB. A write copies and retires one node of each index it changes,
so a node of 4 KiB would copy, and hold back under a held read, four times the bytes for
every write. The engine measures it again. An index whose four widest entries, every text
part a copy of 64 bytes, do not fit a leaf of 1 KiB, or four widest separators an inner
node, takes the smallest size class above that holds them. An inner node of 1 KiB holds
four separators of at most 234 bytes, so this begins at four text parts in one index, or at
three when the fixed parts and the null bitmap take 32 bytes or more together: 31 still
fit. An index whose four widest entries do not fit the largest block of 64 KiB fails the
open with `InvalidSchema`, as a fixed part of a root beyond one block does: a rule of the
schema language, the same on every node, which `LatticeIndex` states with the widths. 251
text parts that are never null fit, 252 do not.

### Fences

A node keeps no fence of its own. The fences of a node are the separators of its
parent on each side of it, or further up when it is the first or the last child: a
descent passes them on its way down. LeanStore stores both fences in each node, which
costs two keys a node and their copy with every copy of the node; here a reader that
needs the next leaf already passed its fence. A fence may carry the edge identity below
every one in place of an entry's ("Writes", the separator of a split). A descent at it
still lands on the first entry of the next leaf, since no entry has that identity.

## Text keys

An entry holds a copy of a text key of 64 bytes or less, whatever the storage mode of
the field: a Dictionary text of that length is copied as a Plain one is, and no
reference is taken for it. A longer key references the text entry its root already
references. For that, a field that is part of an index stores a value longer than 64
bytes as a text entry whatever its storage mode, a rule of the layout compiled from the
schema; such an entry is found by its bytes, so equal long values of an indexed Plain
field are stored once. A value of 64 bytes or less of an indexed field stays in its root:
an indexed value is never moved out of the root because it is indexed. The owner chose
this form on 19 November 2026; the prototype measured a search by a copied key three to
five times faster than through a shared entry at 8 and 32 bytes, and sharing short values
cost a read by the primary key 14 to 25% at 8 bytes.

**No prefix beside a shared key.** A shared key does not carry its first 8 bytes beside
the reference. Measured in the engine on the rented machine on 20 November 2026, with
keys of 100 and 200 bytes, the prefix made a search 1.26 and 1.30 times as fast where the
keys differ in their first bytes, and 0.89 and 0.93 where they share them, as numbered
logins, addresses and paths do; long keys usually share their heads. The head byte 254
stays kept for a form of its own; nothing of it is built.

### Text references

A text entry has one count, and a block holds one reference for each Text descriptor it
contains, from the moment it is written until it is freed
([strings](../decisions/strings.md), Q04.4, the settlement of 18 November 2026). A node of
an index follows the same rule: it holds one reference for each shared key among its
entries and separators. The publishing thread takes a reference by each shared text ID
when it writes a node for publication. This allocates nothing and cannot fail. The drain
releases those references by ID when it frees the node. A separator that is a copy of a
long key keeps its text entry alive after the entity is gone, as long as the separator is
in the tree.

The cost is one reference taken for each shared key of each node a write copies, and one
released when that copy is freed. In an index whose keys are all longer than 64 bytes a
leaf holds up to 42 of them, about 28 at the fill random inserts leave, so a write takes
and later releases about that many; in an index whose keys are copied, none. The rule is
the one of every block, confirmed for index nodes. Measured on the rented machine on 20
November 2026, with keys of 100 and 200 bytes, references held for each entry by its root
instead of for each node made a replace that changes the key 1.45 to 1.51 times as fast,
and an insert and a delete 1.9 to 2.1, with a search unchanged; that would change the rule
of the decision on strings. Compaction kept per-node ownership and moves shared text by
updating its locator. The stable ID and its reference count survive the move.

## How a reader descends, and why it is safe

A read enters the protection of reads, loads the address of the root of the tree, and
goes down: at each inner node it finds the child whose range holds the key and loads its
address, until a leaf; in the leaf it finds the first entry at or after the key. Then it
leaves. It writes nothing but its slot of the protection.

What is written after a node is published: nothing but the child addresses of an inner
node, each replaced by the publishing thread with one store of 8 bytes on an 8-byte
boundary.

- **The publishing thread** fills a new node, which no reader can reach, with plain
  stores: its header, its offsets, its entries or separators, its children. It publishes
  the node by a store with release semantics (`Volatile.Write`) of its address into a
  child of the live parent or into the root of the tree. On x64 that store is an ordinary
  `mov`, and stores are not reordered with earlier stores; on ARM64 it is `stlr`, which
  orders every earlier load and store before it. A text entry that a new key references
  was written before, and is published before the node that references it.
- **The reader** loads the root and every child address with acquire semantics
  (`Volatile.Read`): on x64 an ordinary `mov`, since loads are not reordered with later
  loads; on ARM64 `ldar` or `ldapr`, which orders every later load after it. It reads the
  node behind the address with plain loads, and sees all of it as the publishing thread
  wrote it. It does not rely on the order of loads that depend on an address: every
  address it follows is itself an acquire load.
- **An aligned 8-byte store is atomic** on both, so a reader sees an old address or a new
  one, never a mixture. The children of an inner node lie on 8-byte boundaries: a block
  starts on a 16-byte boundary, and the node header is 8 bytes.
- **Nothing a reader reaches is freed while it is inside.** The publishing thread unlinks
  a node by the store that publishes its replacement, then retires it tagged with the
  current epoch; the drain moves the epoch on by a full fence and reads the slots of the
  readers. A reader enters by a compare-and-swap, a full fence, before it loads the root.
  Of the two, either the publishing thread sees the reader's slot and keeps the node, or
  the reader sees the new address and cannot reach the old node
  ([epochs](epoch-protection.md)).
- **A descent through nodes of different moments is right.** A node's separators never
  change. A child is replaced in its live parent only by a copy that holds the same range
  of entries; a split or a merge changes the separators, so it copies the parent too and
  publishes the parent higher up. So every node a reader reaches from a parent lies
  within the bounds that parent gives it, and every entry it reads was in the tree at
  some moment of its descent.

There is no state a reader can see half written, so it checks no version and never
retries. What looks again is the read of one value of a unique index, and for the value,
not for a node ("The read by the full key of a unique index", below). The reads of the
root entries that a search makes afterwards follow the stamp of the root entry, as a
read by key does.

## Writes

The publishing thread is the holder of the lock of the writes. An index write is an insert
of an entry, a remove, or a rewrite of an entry at its place.

- **Insert.** The leaf of the entry is copied with the entry in it. A full leaf splits
  into two new leaves, in the middle of its bytes, or at the insert point when the insert
  continues a run (below), and its parent is copied with one separator and one child
  more, or splits in turn; a root that splits gets a new root above it. An entry appended
  after the last entry of the last leaf leaves the full leaf as it is and starts a new
  one, as LMDB biases its split, so ascending keys leave full leaves.
- **The separator of a split** is the first entry of the second leaf, except after a split
  at the insert point between two keys ("A run inside the tree"). There it is that entry
  under the edge identity below every one, the identity a search from the start of a key
  compares ("The search by a full key"). Such a search compares equal to it and descends
  right of it, onto the first entry of the key, in one descent. With the first entry itself as the
  separator, it would descend into the first leaf, land after its last entry and descend
  again at the fence. PostgreSQL does the same (`nbtsearch.c`, `_bt_compare`, at the
  commit in "Sources"): it truncates the heap TID of a pivot made between two keys to
  minus infinity, so that a search for the key does not descend to the left page. Only a
  search that gives every part of the key meets that identity as equal. A search by fewer
  parts stands before such a separator, since entries those parts equal may lie left of
  it: the start of a walk, or a prefix of a composite key. nbtree draws the same line,
  counting a scan key above a truncated pivot only when it gives every attribute the
  pivot keeps. Every entry of the first leaf has a lower key and stays below the
  separator, and every entry of the second is at or after it. A split at the insert point
  ends a leaf where one key's run meets the next key's entries, so without this rule
  every search from the start of such a key would make two descents. On the rented ARM64
  machine that cost 11% to 16% of the reads of the first item of one of 16 keys. A split
  in the middle and an append keep the first entry of the second leaf as their separator.
- **Remove.** The leaf is copied without the entry. A leaf left below a quarter of its
  bytes merges with a neighbour under the same parent when both fit three quarters of a
  node, and the parent is copied without the separator between them. A leaf left empty
  goes away from its parent. Inner nodes are not merged; one left without children goes
  away from its own parent, and a root left with one child gives way to it. A tree left
  without entries has no node.
- **Rewrite.** The leaf is copied with the entry's new bytes; when they do not fit, it
  splits in the middle of its bytes, never at the insert point.

Each new node is written whole and published by one store, into the nearest node that is
not copied, or into the root of the tree. A copy of a leaf, and a merge of two, moves the
entries it keeps as blocks: the entries before the changed one in one copy and those after
it in another, and for entries behind offsets their offsets moved by the one distance the
block moved; the bytes the edited leaf takes are those of the leaf with the one change,
without a walk over its entries. After the store, the nodes it replaced are
retired. A split of a full node into two always fits: a leaf holds at least four of the
widest entries of its index, an inner node four of its widest separators.

### A run inside the tree

Ascending keys that end inside the tree would leave leaves half full if a leaf only split
in the middle: a run that goes in front of the entries of another run, or runs loaded side
by side, as an index by region and login is loaded in the order of the logins. The leaf
that holds the end of the run holds the first entries after it too, so a new entry of the
run goes inside a full leaf, and a split in the middle keeps the entries after the run
beside its end, in every leaf the run passes. So a leaf that is not the last splits where a
run inserts, as InnoDB splits a page after inserts in one direction, and the part the run
leaves behind stays full. A run is told only once it has continued *T* times in one leaf
(below), so it needs a leaf whose free half holds *T* of its entries: in an index whose
leaf holds few of its entries, such as one of two texts near the length of their copy, a
run that starts from a half leaf may split it in the middle again and keep today's fill.
Where a run starts, it may leave one leaf about half full: the part a split at the insert
point leaves with the new entry starts its count again, and when the entries of the other
run beside it leave room for fewer than *T* more, the next entry of the run splits that
part in the middle.

Each leaf keeps a record in its header, written with the leaf: 1 plus the place of the
entry its last insert placed, 0 for none, and its run length, the consecutive inserts each
placed right after the one before, up to the threshold *T* of its index, the leaf credit
*c* of the index ("The reservation") and at least four. An insert at place *p* continues
the run of a leaf when the leaf records a last insert and *p* is the place right after the
entry it placed.

- **Into a leaf that is not the last.** A copy that fits records the insert as its last,
  with a run one longer, up to *T*, when the insert continues the run, or with none. When
  the leaf does not fit the insert, a continuation of a run of *T* splits it at the insert
  point: the first part holds the entries before *p* and the new entry when they fit a
  leaf, otherwise the entries before *p* alone, and the second part the rest, with the
  separator of a split above. At the end of the leaf that rewrites the full leaf whole and starts
  a leaf with the new entry alone: three nodes and two places, as a split in the middle.
  Any other overflow splits in the middle. After either split the part that holds the new
  entry records it as its last insert, with no run, and the other part keeps no record.
- **Into the last leaf, or an empty tree.** The rule of the last leaf above; every leaf
  such an insert writes keeps no record. So does every copy that a remove, a rewrite or a
  merge writes.

The bounds of the rule follow from the layout. A continuation has *p* of 1 at least, since
the record of a last insert is, so a first part holds an entry. At the end of the leaf the
entries before *p* and the new one are the whole edited leaf, which does not fit, so a
first part that holds the new entry leaves entries in the second. Otherwise the entries
before *p* take more than a leaf less the new entry, so the second part holds the new
entry and fewer bytes than it beside it: less than two of the widest entries, which a
leaf holds. The run length is at most 64, the most a credit is, and the place at most the
count of the leaf, so the record takes the two fields the header had spare.

What the record tells apart:

- **Random inserts** seldom land right after the last one, and a split at the insert point
  needs *T* of them in a row, so they keep the split in the middle and the fill they have.
- **An entry placed after each entry in key order**, as the churn trace of the memory gate
  places `x~moved` after `x`, never makes a run. In a single write the remove of `x`
  clears the record before `(x+1)~moved` arrives. In a write batch, or a transaction a
  child applies, every insert of a publication comes before every remove
  (`ChangePublisher`), so `x+1` still lies between `x~moved` and `(x+1)~moved`, which lands
  two places after the entry the last insert placed, not right after it. The same holds
  where `x~moved` enters the next leaf at its start, or a split separates `x` from
  `x~moved`.
- **Descending keys.** An entry placed before the one the last insert placed is never a
  continuation, so descending keys are treated as random. The first may continue a run
  that ended at the end of a full leaf: the leaf is rewritten whole, with no record, and
  the entry starts a leaf alone. Each later entry lands in front of the one before it, and
  leaves split in the middle, so no chain of leaves of one entry forms, the failure MySQL
  Bug #67718 reports of a full page left as it is when a split falls at its end.

The publishing thread reads the record in the 8 bytes of the header it reads anyway, and
its descent records whether a leaf is the last as it takes the last child of each node on
the way. A split at the insert point copies as many bytes as one in the middle; a run
inside the tree splits about once a leaf instead of once a half leaf. A reader reads
nothing new.

On the reference fixture the six secondary indexes are 90% to 100% full after load, by the
bytes their leaves hold in entries and offsets, and Group.ByName keeps 242 or 243 nodes
through 20,000 cycles of the write trace, whose pass that renames every group to a name
before the old ones is a run inside the tree (the scenario `index-leaves` of the
measurement program). The churn trace still leaves the leaves it passes half full: it puts
an entry beside every entry, which is no run, and the leaves keep the room for later
inserts.

### The entries of one write

What one write does to one index is the entry its old state contributes against the
entry its new state contributes: the same bytes, nothing; an insert of the entity, an
insert; a delete, a remove; another key, an insert of the new entry and a remove of the
old; an equal key in other bytes, a rewrite. Equality under the comparison of the index is
not the rule for nothing, since an entry holds the bytes of its own root: a text changed in
case only, a Decimal of another scale, +0 and −0 or NaNs of other bits are equal keys in
other bytes, and rewritten.

It is decided once, in the hold that prepares the write, once the new root is written, and
recorded with the prepared change, one bit for each index and one more for a rewrite; the
reservation, a withdrawal, the publication and the top-up of the reserve read it, and a
replace that leaves every entry as it was passes every index by. The decision reads the
stored fields of the two roots instead of building their entries, by the rule an entry is
written with: a part null in both is the same, whatever bytes lie under the null, and null
in one only is not; a fixed part is the same when its stored bytes are, so a DateTimeOffset,
stored as its UTC ticks, with another offset alone is the same; a text of 64 bytes or less
when its bytes are, wherever they lie, never by its descriptor, whose offset depends on the
root; a longer text when it references the same text entry. Whether two entries that are
not the same have equal keys is the order of the index applied to the two roots. So the
publication builds only the entries it inserts, removes or rewrites, each once. The masks
have a bit of their own for the first 63 indexes of an entity type; the last bit stands for
every index from the 64th on, which each step decides again by the same test, which builds
no entry.

The entries of a write are installed in the hold of the lock that publishes its root,
each by its own stores, in this order: the new entries are inserted, the root is
published, the old entries are removed or rewritten. Between those stores a reader may
find the new entry before the root has the new key, or the old entry after the root has
lost the old key; the check of every entry against its root covers both. A publication
of several changes, as a master publishes a write batch and a child a transaction of
several effects, inserts the new entries of all of them first, then stores every entity,
then publishes its position, and removes the old entries after it ([the write path](write-path.md#how-a-publication-is-made)).

### The owner of a value of a unique index

A write that sets a value of a unique index, an insert, or a replace that moves its key,
is checked in the hold that prepares it, after the change of every index is decided and
before any node is reserved, so that a refused write takes nothing from a pool. A key with
a null part is not checked. Between two publications the tree holds one entry for each live
root and nothing else, so the owner of a value is the entry of that value: one descent to
the first entry at or after the entry of the new root under the lowest identity, compared
by the order of the index, which is the comparison of every part; where that place is past
the end of its leaf, one more descent at the fence, to the first entry of the leaf beside,
as a walk goes on. The fence is a probe there and never an owner: a separator is a copy of
an entry made when its leaf split, and it stays in its inner node when that entry leaves its
leaf, since a remove changes the leaf alone and only a leaf left empty or a merge takes a
separator away; so a separator may be the copy of a removed entry, or of an entry rewritten
since. A replace that keeps its key, in the same bytes or in others, is not checked. No key
is built from the values of the write, since a write forwarded by a child brings only its
root. The writes prepared and not published, which the tree does not show, are the write
coordinator's to know ([the write path](write-path.md#two-writes-to-one-entity)).

The changes of one publication, as a write batch on a master or a transaction a child
receives, are checked together, on the state they all leave (`ChangePublisher.TryReserve`),
after every one of them is decided. The entity types are taken in the order of their first
change and the unique indexes of each in the order of their declaration, and every unique
index is checked. In an index, every value a change sets is looked up as above, and an
owner that a change of the same publication frees, by a delete or by a move of its own key,
is no conflict; then the values the changes set are sorted by the order of the index, of
equal values the earlier change first, so that two changes that claim one value lie side by
side and the later one conflicts. The conflict reported is that of the change that comes
first among the changes, in whatever entity type and index, and of the indexes in which
that change conflicts the one declared first in its entity type
([Q58](../work/open-questions-answered.md#q58-which-member-of-a-batch-is-the-failing-one-when-two-of-them-claim-one-unique-value)). So
one publication may exchange the values of two entities, or free a value and give it to
another entity, which no order of single writes could apply one at a time. One change
makes one descent for each index in which it sets a value, as before.

### The reservation

Nothing grows inside a publication. In the hold that prepares a write, each index it
changes reserves the nodes the publication can take, as prepared blocks of the arena,
counted in its prepared bytes and in the budget, and as many places in the retired list.
A write withdrawn before its publication gives them back; a prepared, unpublished write
holds them while the persistence step is busy, and no reader can reach them. A reservation
the arena cannot hold takes nothing and is refused as a write the memory budget cannot
hold is: before its commit. So is a reservation whose bound the pool cannot count, more
nodes or places than an Int32 holds.

The writes prepared and not published share one pool for each index. While *p* inserts,
rewrites among them, and *q* removes wait, the pool holds their *need*, the most nodes
their publications can take from the tree as it is now:

> *Need* = *p* · (2*h* + 1) + 2*S* + *q* · (*h* + *G*(*p*) + 1),

where *h* is the height of the tree now, *G*(*k*) the most levels *k* inserts can add to
it, and *S* = *G*(0) + … + *G*(*p* − 1), the levels the inserts before each insert can
add. With *r* the inserts the root takes before it can split and *I* the separators of
its widest form an inner node holds before it is full, at least four, *G*(*k*) is 0 for
*k* ≤ *r* and 1 + ⌊(*k* − 1 − *r*) / *I*⌋ above it. The sum has a closed form, so that the
need costs the same for any number of writes waiting: with *m* = max(0, *p* − 1 − *r*),
*a* = ⌊*m* / *I*⌋ and *b* = *m* mod *I*, *S* = *m* + *I* · *a*(*a* − 1) / 2 + *a* · *b*
(`NodePool.Need`, which a test of the engine holds against the sum). Why it is
enough:

- An insert at height *H* splits at most every level and adds a root: at most two nodes on
  each level and one more, 2*H* + 1, and it retires at most one node on each level. A
  remove copies at most one node on each level, a merge of two leaves taking one for
  both, and retires at most one more, the neighbour of that merge: *H* + 1 serves both
  counts.
- The height grows only when the root splits. The root takes *I* minus its separators or
  entries, at least none, inserts before it can split, since a node with fewer than *I*
  fits one more; a root made by a split holds one separator, and one insert adds at most
  one separator to any node; a leaf holds at least as many of the widest entries as an
  inner node holds separators, so a root leaf grows no sooner. So the *k*-th insert finds
  the tree at most *G*(*k* − 1) levels above *h*, and every remove at most *G*(*p*). A
  remove never grows the tree, nor makes its root fuller without making it lower by a
  level, so the order in which the waiting writes are published does not matter.
- A preparation tops the pool up to the need of all writes that wait, with its own
  counted; a publication and a withdrawal never take a node, and what they give back is
  counted at the tree as it is then. A publication takes at most the first share of the
  need and leaves the need of the rest no larger than what is left: a split makes a root
  of one separator, which counts its growth from there, and a remove that lets a fuller
  child take the place of the root lowers the tree by a level. A withdrawal only lowers
  the need.

The need grows with the square of the inserts waiting, since each insert is counted at
the height the inserts before it can reach. A second bound, by levels, grows no faster
than the inserts and counts how full the tree is: from a tree with nothing waiting, *p*
inserts and *q* removes, published in any order, take at most

> *Bound* = *p* + 2 (*s*₀ + *s*₁ + …) + 2*q*

nodes and retire at most

> *PlacesBound* = *p* + (*s*₀ + *s*₁ + …) + *q* · (*H* + 1)

where *s*ⱼ is the most splits level *j* can make, the leaves at level 0, and *H* is one
more than the levels that can split, or the height of the tree if more (`NodePool.Bounds`;
a randomized test of the engine holds both against what publications take and retire, for
an Int64 index and indexes of one, two and three text parts, random, ascending and spread
keys, the widest entries put into the fullest leaf, and removes that merge and empty the
tree, through splits of the root and growth of the height; and for runs inside the tree:
runs in front of the entries of another run, of the widest texts and of narrower ones,
interleaved runs, a run that turns random and back, descending entries after a full leaf,
the churn pattern in single writes and in a write batch, rewrites, and removes that merge
the leaves splits at the insert point left nearly empty, with a test that builds a split
at the insert point of each form, and at the end of a leaf, and states that each
occurred). An insert that splits *s*
levels takes 2*s* + 1 nodes and retires at most *s* + 1. A remove takes at most two nodes,
a merged leaf and the copy of its parent, since every other node of its path changes only
one child address, in place; it retires at most the nodes of its path and the neighbour
of a merge, and only a split of the root makes the tree higher.

How often a level splits depends on how full its nodes are. Let *C* be the bytes a node
of the level holds and *w* its widest item: an entry with its offset in a leaf, a
separator with its offset and the child after it in an inner node, the first child aside.
A node of *b* bytes fits any item while *b* + *w* ≤ *C*, so it splits only within *w* of
*C*, and it takes ⌊(*C* − *b*) / *w*⌋ inserts of the widest item before it may. A node a
publication makes takes a number of them first, the *credit* *c* of its kind:

- A leaf splits in the middle of its bytes, and each half holds at most half of them,
  rounded up, and one widest entry less a byte, since the first half stops before the
  entry that would pass the middle; a new leaf holds one entry. The credit of a leaf is
  the lesser of the inserts a half takes and half of those a leaf of one entry takes. A
  split at the insert point is paid for by the run that leads to it (below).
- An inner node splits around its middle separator, which goes up, so each half holds
  at most half its bytes; a new root holds one separator. The credit of an inner node is
  the inserts a half takes, 1 at least, since an inner node holds four of its widest
  separators.

The *progress* of a node is what it has made of its credit, *c* − min(*c*, ⌊(*C* − *b*) /
*w*⌋), and for a leaf its run length *R* up to the credit beside it, min(*R*, *c*) ("A run
inside the tree"); the progress *P* of a level is the sum over its nodes, so at the leaves
it holds *Q*, the sum of min(*R*, *c*) over the leaves. The last leaf counts its progress
toward twice the credit, since an entry after its end leaves a full last leaf as it is and
starts a new one, and the full leaf may split later. An insert that does not split a node
raises the progress of its bytes by at most one, and at the leaves the run length of the
leaf by at most one more, so by at most two; an insert into the last leaf records no run. A split takes *c*
away: the node had all of its credit and its halves start with none, or the new last leaf
with at most *c* of its two; an entry after the end of the full last leaf takes the second
credit and leaves the first to the leaf, no longer last. A split at the insert point
consumes a full leaf, *c* by its bytes, and a run length of at least *T*, no less than *c*,
while its parts, neither with a run, have made at most *c* of their credits together: it
takes *c* away too. A remove lowers what it copies and clears a run, and at the leaves
raises the progress by at most 2*c*: a leaf it empties may make another the last leaf,
which gains its second credit, and a merged leaf, of at most three quarters of a node,
starts with at most its credit, or both as the last leaf. So a level above the leaves that
gets *k* inserts — the separators the splits below send up — makes at most

> *s* = min(*k*, ⌊(*P* + *k*) / (*c* + 1)⌋)

splits, and the leaves, whose *k* inserts are the *p* entries, at most

> *s*₀ = min(*k*, ⌊(*P* + 2*k*) / (*c* + 2)⌋),

with *P* the progress of the level at the base, and at the leaves the second credit of the
last leaf and 2*c* for each remove added to it; a level sends as many separators up. Each
quotient is less than *k* exactly when *P* < *k* · *c*, and the pool computes it only then;
at or above that threshold, the bound is *k*. A level above the tree has no progress, so
from there the splits at least halve from one level to the next, and the sum ends. The
bound is linear in the changes or better.

The pool keeps the progress of every level: the tree tells it of each node it writes into
the tree and of each node it replaces, with its used bytes and the run length of a leaf,
and the pool adds or takes away the progress of the node in the hold that publishes. A
node with space for its full credit has no progress by its bytes, which the pool can tell
without dividing. A read pays nothing. The pool keeps
room for every level the tree can reach while the changes reserved wait, and the
path of the descent as many: one more than the levels that can split, since only a split of
the root adds a level, which are at most the levels of the tree, the leaves of an empty
tree among them, and ⌊log₂ *p*⌋ above them, where each level splits at most half as often
as the one below.

That bound holds for a sequence of publications from the tree as it was when the sequence
began, not again at the tree after each of them, so the pool keeps a ledger
(`Indexes.NodePool`): the tree at its base, its height and the progress of its levels,
the inserts and removes reserved since then and not withdrawn, and the nodes taken and
the places used since then. The base is the tree as it is whenever nothing waits, and it
moves to the tree as it is when the bound of the changes waiting, counted from there, is
no more than what the ledger leaves; with nothing published since the base, the tree is
the base. The pool holds the lesser of the need at the tree as it is and what the ledger
leaves of the bound, nodes and places alike: each is enough by itself, a publication
lowers what the ledger leaves by exactly what it takes, and it leaves the need of the
rest no larger than what is left. For one insert into a tree of height *h* of 1 or more
the bound is at most the need, 2*h* + 1, and less when a level above the leaves has less
progress than its credit; for one remove at a height of 2 or more the bound is the lesser,
2 nodes against *h* + 1.
A Debug build asserts after every preparation, publication and withdrawal that the pool
and the places hold at least the lesser bound of the writes still waiting, and that the
ledger never takes more than it was charged.

The multiply in the split bound fits in `long`, including when the ledger counts more
than the current Int32 reservations. With positive leaf credit the base must move before
it can retain 2⁵⁰ charged inserts. When removes are fewer than half the inserts, each
split adds one leaf and each remove loses at most one. The leaf split bound then has at
least ⌊2*p* / (*c* + 2)⌋, no less than ⌊*p* / (*c* + 1)⌋, minus the maximum live leaf
count still unused. With at least half as many removes as inserts, the bound allows every
insert to split. An ordinary split consumes a leaf ready to split, and its halves, a
merged leaf and a new singleton each fit one more widest entry; a split at the insert
point consumes a full leaf and a run length of at least *c*, one of its parts may be full,
and neither has a run length. An insert or rewrite without a split can make another leaf
ready, and an insert can add one to the run length of a leaf. A split by an append at the
right edge saves a node and a retirement; a split at the end of a leaf inside the tree
saves none. The unused splits and those savings leave more than the bounds of the waiting
changes at that threshold. There are fewer than 2³² live entries even while old and new
keys overlap, and the credits are at most 64, so the run lengths add at most 2³⁸ to the
progress of the leaves, and twice the inserts arriving at them stay below 2⁵¹. With zero
leaf credit the inner credit is one, so the product fits for any nonnegative `long`
count.

The reserved nodes are linked through their own payload, each holding the address of the
next in its first bytes, so the pool takes no managed room for them: a reservation the
arena refuses leaves nothing behind. A reservation whose nodes do not fit beside the slots
in use under the memory limit is refused before it takes any, so that it obtains no
segment for nodes it would give back. The places in the retired list are managed room,
reserved once the nodes are had.

**The standing reserve.** Once a preparation has touched an index, its pool keeps the need
of one change of key, an insert and a remove, at the tree as it is: *Need* with *p* = *q* =
1, 5 nodes for a tree of one leaf, 11 or 12 at height 3. A write then takes its nodes from
the pool, about one for an insert or a remove and two for a change of key, and the next
preparation that touches the index tops up what it took, instead of every write taking its
whole need from the arena and giving the rest back after its publication. The reserve is
taken by the first preparation that touches the index, not at the open. While writes wait,
the pool holds at most the larger of their bound, the lesser above, and the reserve; with
nothing waiting, at most the reserve, and the close frees it with the arena. A Debug build
asserts that limit after every change, with the lesser bound. Its nodes are prepared blocks,
counted in the prepared bytes, which are therefore above zero once a write of an indexed
type has returned, and against the memory limit, like any other bytes. The places in the
retired list follow the need alone: places held for no write would keep the retired list
from letting its room go.

The reserve is never the reason of a refusal: a write is refused for memory only when it
does not fit beside the stored data, never for memory other writes hold for a time
([write admission](../decisions/write-admission.md)).

- A preparation takes the lesser bound of its write first, and once every index of the
  write has it, tops each pool up to its reserve as far as the arena gives; a top-up that
  cannot be had is not a failure.
- A publication gives back what is above the larger of the lesser bound of the writes
  still waiting and the reserve. A withdrawal gives back what is above that bound, the
  reserve with it: what a write took and did not publish goes back to the arena, never
  into a reserve.
- Before a write is refused for memory — in its resolution alone, after what is retired
  was freed; on a child before it stops following, or before a root of its load ends the
  open — every index of the database gives back what its pool holds above the lesser
  bound of the writes still prepared, and the write is tried once more, taking its own
  and no top-up. It is refused only when that try fails, and then leaves every pool at the
  lesser bound of the writes still prepared, which for a write resolved alone is nothing.

So a database with many indexes and a small memory limit opens, and writes to it whatever
fits by itself.

For one insert into an index of height 3, with nothing else waiting, the need is 7 nodes,
7 KiB, while a publication takes about one; the pool keeps what is left up to the reserve
for the next write.

What it costs when many changes wait: the *k*-th insert is counted at the height the
inserts before it can reach, so the need grows with the square of the inserts prepared
and not published, divided by *I*. By the formula, 600 inserts waiting on an index of one
Int64 part, *I* = 40, of height 3 whose root has room for 20 need 13,170 nodes, about
13 MiB, and the pool holds the lesser of that and their bound by levels. For the users of
the reference fixture, 100,000 loaded in the order of their keys, whose three indexes have
full leaves, a batch of new users waits with 10.8 nodes of 1 KiB a user in the pools of
the three indexes at 1,000 users, 7.4 at 10,000, 72.4 MiB in all, and 6.0 at 100,000
(the scenario `index-leaves` of the measurement program). Of that, the run each waiting
insert may add, which the bound of the leaves counts, takes 0.2 to 0.3 a user in each
index at 10,000 and 0.3 to 0.5 at 100,000. Its publication takes, by construction, a copy
of a leaf for each insert and two nodes for each split, gross, so a little more than one
node a user in each index; the scenario does not publish the batch. No mode built today lets more than one write wait: the persistence step
of MemoryOnly completes in the hold that prepares the write, and a child prepares one
transaction of its stream at a time; the roots of its load touch no index. A transaction of many changes
reserves for all of them at once, each index once for their inserts and removes together,
and so does a write batch, prepared whole before its publication.

### The retired node

A node that a write replaced is a retired item of its own kind, freed by the drain like a
retired root. Freeing it releases the reference of every shared key it holds and then
frees its block. Its bytes toward the next look of the drain are its slot and the slots of
the text entries its shared keys name, as a retired root counts the text entries it
names: an over-count, which only brings a look earlier. Each index write retires about one
node, so the moves of the epoch follow the rule of the drain: on the prototype 78 for
10,000 writes to an index, which did not show as a cost of the read by key.

## The search by a full key

A search by the full key of an index is a step at a time, like an enumeration, and holds
between two steps only the key and the identity of the last entity it returned:

1. It enters the protection of reads and descends to the first entry of the key after the
   last identity returned. If the leaf ends before such an entry, it descends once more
   at the fence of the leaf, the separator above it, at or after which every entry of the
   next leaf lies. No entry of the key: the search ends.
2. It takes the root entry the identity names by its stamp, whatever its state, as a read
   by key does, so that it waits through the mark, or a stamp above the position, of an
   entity of a publication in flight and ends at its position or a later one, never before
   it. The root entry of an insert whose root is not stored yet holds the mark, so the step
   waits for it as well. No entry the tree names keeps the mark for good: the entries of an
   insert enter the tree in the publication that stores its root entry after them, and
   those of a delete leave before its root entry is retired; a publication that fails
   between the two faults the database, and the wait then reports `Unavailable`. An entry
   that is not live, a delete, is passed over. A step whose take waited goes on from there
   ("How a range is walked", below).
3. It checks the root against the key; an entry whose root no longer has the key is
   passed over.
4. It copies the root, remembers its identity and leaves the protection. The entity is
   built outside it, and only then does the search move past its identity, so that an
   entity whose build fails is read again by the next step. The time the failed step spent
   and a failure of a limit it recorded stay with the search.

A step whose walk finds no entry left ends there, without an entity, whatever the database
published during its round ("How a range is walked", 7, below). An entity deleted and created again while a search
runs has a new root entry, so a new identity, which can lie after the one the search
returned before; the search passes it over by the keys it remembers, as every walk does
("How a range is walked", below).

The step that finds an entity sees the end of the run as well when it can: the entry
after the one it found, in its leaf, has another key; or that entry is the last of its
leaf, and the leaf has no fence, or a fence of another key, above which every entry of
the next leaf lies. Then the search keeps the sequence of that step, the sequence of the
entity it returned, and its next step ends there without a descent. A fence of the key
says nothing: then the next step descends as before. The next step still enters the
protection, so that a step after a close is refused as every step is. A lazy search so
ends at the sequence of the step that returned its last entity, not at the sequence of a
later call.

A search by the full key of a unique index with no part null ends at the entity a step
returns, whatever the fence shows: at the sequence of that step the entity held the value,
and no other root did ([unique indexes](../decisions/unique-indexes.md): non-null full-key
equality has at most one matching root). A root a later step could meet took the value
after it, when the owner moved away between two steps, and the search would return two
owners of one value. So a search by the full key of a unique index, with no part null,
returns at most one entity, also when writes move the value while it runs, and none when its
Offset passes over the owner. Whether a search ends so is decided once, when it starts
(`IndexSearch`), for every form that steps: the lazy search and `Find` with options, its
Offset and its Limit, through a class and by name; a step that returns an entity or passes
over one by Offset only reads that choice. A key with a null part, a key of leading parts
and a range end as any search does.

An answer reports no position. A caller that depends on a write waits for its position
before the search, and the search then sees that position or a later one; it is no
snapshot of the run at one sequence, which the contract does not promise (`ILatticeIndex`:
a search "is not a snapshot").

The key is bound to the fields of the index once, outside the protection, and its fixed
parts are written on the stack in their stored form, by the one writer of that form the
root writer uses as well (`Storage/Values/StoredScalars.cs`; an entry copies its fixed
parts from its root as they lie); a search allocates what it returns and nothing for a
comparison. A root entry met in a node is never released and given to
another root while the search is inside, because the entries of a delete leave the tree
before its entry is retired, so the identity needs no check of its generation.

A lazy search, `Find`, is one object: the enumerable it returns is also the enumerator its
first `GetEnumerator` gives, and it holds the bound key once and where the search stands
between two steps (`IndexSearch`): the identity after the last entity returned, the
sequence of an end a step saw, the read limits and what the search has spent of them, its
direction and its Offset, and the reference to what a walk of more than one entity
remembers (`WalkProgress`, "How a range is walked", below), which the search lets go of at
its end, on `Dispose`, when a read limit fails it and at a step after the close or after a
fault of the database; a further `GetEnumerator` is a search of its own. The search key of a step
refers to that bound key and does not copy it. A search that returns one entity so
allocates that object and the entity: through a class 360 bytes and the entity, by name 352
(`SearchObjectAllocationTests` gives the composition). `Find` with options
runs its search to its end with the search on its stack, and allocates the list of its
result and the entities.

### The scratch of a search key

A round compares every entry it meets with the bound key, so it writes the key once, before
it enters the protection, in the form the comparison reads (`Engine/Indexes/SearchKey.cs`).
The scratch lies on the stack and has five places, the four values of an `Equal` and the
bound of a range after them. Each has a bit that says it is null, 16 bytes for a value of
fixed width in its stored form, and 256 bytes for the UTF-8 bytes of a text compared Ordinal
in a UTF-8 database.

Two kinds of values are read from the bound key at each comparison instead, one part at a
time: a composite reference, of which only the null bit lies in the scratch, however many
parts it has; and the value of a field after the fifth, in a key as wide as its index
(`IndexKey.ThenEqual`). Its null, its fixed bytes and its text come from the key, and the
text is compared decoded. An entry is compared on such a field only when the five before it
are equal. So neither the stack of a round nor what a search allocates for a comparison grows
with the width of a reference or of a key.

### The hot key

A key that many entities share is one long run: the prototype checked a run of 6,000
identities beside a writer. Its separators are whole entries, key and identity, so a
descent to one entity of the run is as long as to any other, and a write of one of them
copies one leaf of the run. A search returns the run one entity a step, each step one
descent and at most one more at a fence. What a hot key costs is the key repeated in
every entry and in every separator inside the run: there are no posting lists.

## The read by the full key of a unique index

`Get`, `TryGet` and `TryView` of an index read the one entity that has a value, as a read by
primary key reads it (`EntityTable.TryRead`, `TryView`): under the same protection, with the
same answer to a close, a fault and a reload, under no read limit, and with no object but
the entity returned; a view allocates none. A key that several entities could match is
refused: one of fewer fields, with a null, a set or a range. Only the way to the root is
another one (`EntityTable.TryTakeOwner`, `Engine/Indexes/OwnerWalk.cs`).

**Why one look is not enough.** The entries of a publication are not one step: all its new
entries enter the trees, then the roots are stored, then the position, and the old entries
leave after it ("Writes", above). A reader meets an entry at one moment and takes the root
behind it at a later one. Between the two a batch can give the value to another entity. The
reader then finds that the old owner has lost the value, and has not met the entry of the
new one. It would say "absent" of a value that had an owner all the time.

**The look.** The read enters the protection once and looks, again if it must, until a look
answers:

1. It reads the position P of the node, descends to the first entry of the key and walks its
   entries: to the end of the leaf, and by one more descent at the fence when the fence is of
   the key.
2. It takes the root of each entry by its stamp, as every read does. A root that is live and
   has the key is the owner, and the read has found it.
3. No owner met is **absent** only if the stamp of every root taken is at or below P, and one
   of these holds:
   - (a) the walk read one leaf;
   - (b) the position is still P after the last descent;
   - (c) the walk read exactly two leaves, the first is still the same node when it is read
     again, and the roots behind its entries, taken again, still have no stamp above P.

   Otherwise the look says nothing, and the next one begins again at 1.

**Why one leaf needs no more than the stamps.** A leaf is the state of its range at one moment
of the descent, which came after P was read. An entity that had the value at that moment had
its entry in the leaf: the entry is there before the position that gives the value and stays
until after the position that takes it away. So the look took its root. If the root no longer
had the value, a later publication changed it, and its stamp is above P. When every stamp is
at or below P, no entity had the value at that moment.

**Why two leaves need more.** A walk begins below every entry of the key, and a separator is a
copy of an entry. So where a leaf began with an entry of the key when it was split off, the
walk begins in the leaf before it and reads the two at two moments. A whole publication can
fall between them: it puts the entry of the new owner into the leaf already read, and takes
the entry of the old one out of the leaf not read yet. The walk meets no entry, and no stamp
tells of it.

(b) excludes that publication. An old entry leaves only after the position, so when the
position is still P after the last descent, the entry of the owner at P was in the tree the
whole time and the walk met it, over any number of leaves. Where nobody writes, (b) answers
and saves a further descent.

(c) finds one moment for both leaves: that of the descent to the second. A published node
never changes, one that was replaced never comes back, and its block is given to no other
node while the read is inside. So a first leaf that is the same node when it is read again was
in the tree at that moment, and the two leaves together held every entry the value had then.
The roots behind the second were taken after that moment. Those behind the first were taken
before it, so they are taken again, and from there the argument is that of one leaf: a root
whose stamp is still at or below P is the one the look has seen, and it is not the owner's.

The range of a leaf can change while its node stays, in two ways, and neither loses an entry.
It grows when the leaf to its right is left empty and goes. The second descent then ends in
the first leaf itself, which holds every entry of the wider range. It shrinks only when a leaf
is added behind the last one of the tree, which leaves the full leaf as it is ("Writes"). An
entry of the value can then stand in the new leaf before the place the second descent goes to,
and the look does not meet it. But just before that leaf was added, the first was the last of
the tree and held every entry the value had. If the value had an owner then, its root was
stored after the look had taken it, so its stamp is above P when it is taken again. If not,
nobody had the value at that moment, which lies within the read. A split that left a leaf in
place under a narrower range in any other way would need an argument of its own here.

The same node alone would not be enough. The entry of a coming owner enters the tree before
its root is stored. The look can pass that entry and take the root in its old state. Then the
publication ends and takes the old entry out of the second leaf, and the look finds that leaf
empty of the value. The first leaf was the same node all the time, and the value had an owner
all the time. Taken again, the root of the new owner has a stamp above P.

(c) says exactly two, because a leaf between two others is not read again: a coming owner
could stand there in the same way, with the entry of the old one in the leaf after it. As
leaves split today no publication builds that state, but (c) does not lean on it. A leaf
between two others holds entries of this value alone, and a leaf left empty goes out of the
tree. So for a value nobody has there is none once the publication that took the value away is
over. A walk can still read more than two leaves then: a leaf added behind the first one while
the walk stands after it sends the walk through the first again, when the separator of the new
leaf is a later entry of the value. Such a look finds an owner or says nothing: the position
has moved, and (c) asks for exactly two leaves.

**A deleted entity** needs no rule of its own. Its root entry keeps the stamp of the delete,
and is given to no other entity until every read that was inside has left. So a stale entry
gives the look that stamp: above P it looks again; at or below P the value was free, or had
its next owner, before the look began. This is why a look and its takes stand in one period
of the protection.

**It ends.** A take waits until the position has reached the stamp it returns, so the next
look begins at a P no stamp seen is above. After that two things ask for a further look:
another publication that moves the same value, and, where the walk reads two leaves, a write
that replaces the first of them between its two readings. Any write into that leaf does,
whichever value it is of, and so does a remove from a leaf beside it that merges the two. No
other write does; one of another entity type never does. So a value nobody has costs one
descent in one leaf under any load, and three descents over two leaves while the writes leave
the first one in place.

Under writes that replace that one leaf there is no fixed number of looks: the read ends with
the first look that none of them falls into.

A child and a recovery publish by the same methods in the same order, so the rule is the same
on every node. `OwnerThatMovesDuringAReadTests` puts a batch at each of these places,
`AbsentValueAcrossTwoLeavesTests` counts the looks for a value nobody has, and
`LeavesThatChangeBetweenTwoReadsTests` splits, merges, adds and empties the leaves under such a
walk. `Find` promises less: it is no snapshot, and may miss an entity whose value moves while
it runs.

The key is written into its scratch once, before the protection, for all looks and for the
next load of a child. It allocates nothing, with one exception: a key of more than four
values keeps them from the fourth on in an array, and one of those given in another type than
its field's, as an `int` for an `Int64`, brings a new array. In ordinary use a read is one
descent, or two where the walk crosses to the next leaf, and one root.

## How a range is walked

A search by the leading fields of an index and a range on the next, in the index order or
its reverse, is the same walk as the search by a full key, which is its narrowest case
(`Engine/Indexes/IndexWalk.cs`, `Engine/Entities/EntityTable.cs`). The tree needed nothing
new for it. A step holds nothing between two steps: no node, no cursor, no slot of the
protection.

1. **Its ends.** The entries of a search lie between two search keys in the order of the
   index: the leading values with the lower bound of the range, and the leading values with
   the upper bound. A search key that gives fewer parts than the index stands before or
   after every entry those parts equal, an edge, which is an identity no root entry has,
   below or above every one; so the order compares the parts the key gives and then the
   identity. Such a key stands before a separator under the edge below every identity
   ("Writes", the separator of a split), which only a key of every part meets as equal.
   An inclusive lower bound stands before
   every entry of its value, an exclusive one after them, and the upper bound the other way
   round. A null is in no range, so a range with no upper end on a part that can be null
   ends before the nulls of that part, at the search key of that null. The walk starts at
   one end and ends at the other, which it never meets, since an edge equals no entry.
2. **One descent.** A step enters the protection and descends once, in either direction,
   to the first entry at or after where it starts, or to the last entry before it
   (`OrderedTree.Seek`): the leaf, the place, and the fence of the leaf on the side it walks
   to, the only one a walk follows.
   Forwards, the next leaf is found by a new descent at the separator above the leaf, at or
   after which every entry of the next leaf lies; backwards, at the separator below it,
   before which every entry of the leaf before lies: the same tree walked both ways, with no
   links between leaves, after LeanStore.
3. **Where it starts.** A search by a full key starts at an identity in its run, after the
   last entity it returned. Any other search starts after the entry of the last entity it
   returned, which it holds between two steps in detached form: a copy that owns the text of
   a shared key, under a head of its own, which the order reads as any entry
   (`IndexLayout.Detach`).
4. **The hint.** Each entry is a hint. The step takes the root entry it names by its stamp,
   as a read by key does, and returns the entity only if the root still has the key of that
   entry, by the order of the index (`SecondaryIndex.HasKeyOf`; for a full key `HasKey`), so
   that it returns an entity only at the place of its key and in the order it walks.
5. **No entity twice.** Over a range an entity whose key moves ahead of the walk would be
   met again under its new pair, and an entity deleted and created again has a new identity,
   so a walk remembers the primary keys of the entities it returned or passed over by Offset,
   as an enumeration does ([queries](../decisions/queries.md), Q07.3.5, and "The keys a read
   has returned", below), and passes over a
   key it remembers. The set, the detached entry and its staging sit in one object
   (`WalkProgress`), made at the first step that returns an entity without seeing the end of
   the search, or that passes over a match by Offset; a search that finds one entity or none
   and passes over no match never makes it. A search by several values or with conditions makes
   it at its first key ("A set of values" and "Conditions on several indexes", below). A lazy search by a full key of an integer or a
   Guid key makes it one step later: its first step keeps only the primary key of the entity
   it returns (`FirstKey`), taken from the root it copied in that step, and the next step
   makes the set and begins it with that key, so a search that takes the first of many
   entities and stops allocates no set and reads that entity once. The kept key counts
   against `ReadMemoryLimit` from the step that keeps it, as everything a search remembers
   does. A String or composite primary key needs the set at the first
   step, since it can need room for managed data outside protection.
   The same applies to `Find` with options,
   which counts its first entity as it adds it, with what the walk remembers; and a search by
   a range, which keeps the detached entry of its entity in the `WalkProgress` anyway.
6. **The early end.** With the entity it returns, a step sees the end of the search when it
   can: the entry after it on the side of travel is not of the search, or the fence on that
   side lies beyond the end, or there is none. The search then keeps the sequence of that
   step, and its next step ends there without a descent, as for a full key; so a Limit gives
   "no more" without a further step.
7. **Rounds and room.** A step walks at most `EntriesPerRound` entries inside one period of
   the protection, the hints it passes over and the matches it skips by Offset included, then
   stands at the next entry and enters again. Where it looks at the members of an entity, each 64 of
   them count as one entry more (`SecondaryIndex.MembersOfAnEntry`), so a look at 20,000 members ends
   the round; it passes one entry at least. What a step needs and does not have, a
   `WalkProgress`, room for a key or for an entry, is counted against `ReadMemoryLimit` and
   made outside the protection, and the step reads its entry anew; a round that cannot write
   where it stands goes on from where the search stood, and what it remembered stays.
   **The end.** The round whose walk finds no entry left ends the search, whatever the
   database published during it; it does not wait for a round in which nothing is
   published, which a writer that never pauses would never give. Nothing reads the sequence
   of an end without an entity.

   *No match present throughout is missed.* Call an entry present throughout an interval
   when it is in the tree, under the same key and identity, from the interval's start to its
   end. The argument has three steps.

   1. *A round meets every entry present throughout it that lies between where it starts and
      where it ends.* A write never changes the entries of a node a round can reach: it
      copies the leaf it changes, and every node it splits or merges, and writes at most one
      child address of a branch in place, which a descent reads either before or after the
      write, each a subtree of the same keys ("Writes", above). A node is retired only after
      every round that entered before its retirement has left (the protection of reads). A
      round descends once per leaf (2, above), to the leaf and its fence, and finds the next
      leaf by a new descent at that fence. Each leaf the round reads holds, up to its fence,
      every entry present at the moment of its descent, and the fence of one descent is where
      the next starts, so the leaves of one round cover the walked part of the range without a
      gap. An entry present throughout the round is present at the descent of the leaf that
      covers its place, so the round meets it.
   2. *Where a search stands moves only over entries it met.* A round stands at the entry it
      stopped before (`EntriesPerRound`, or missing room it then makes), or after the entity
      it returned; a round that cannot write its place goes on from where the search stood.
      So every entry between where the search started and where it stands was met by some
      round, or lies behind a place that was itself met.
   3. *The search.* Take a match present throughout the search. By 2, until a round meets it,
      it lies at or after where the search stands. The round that ends the search starts
      there and walks to the end of the range; the match is present throughout that round,
      so by 1 the round meets it. A match met is returned, or counted by Offset and remembered
      (5, above): it is never missed, and never counted twice.

   An entry not present throughout, one inserted, deleted or moved by a write during the
   search, carries no such promise: it may be met or not, as a separate read may find it or
   not. The same argument holds for any walk that stands only on entries it met and ends at a
   round that walks to the end: an enumeration ends so as well ([the arena
   protocol](arena-protocol.md), "An enumeration"), and a view's lookup is one walk of one
   chain.
8. **A take that waited.** A take that waited for the position of a publication finds its
   entity in the state the publication left, and the step goes on from there. The entries
   it passed before were seen before the position, a member of the same publication among
   them perhaps, passed in its state before or skipped by Offset in it, and they stay
   passed. So a search that runs across a publication, in one step or in several, may
   return some of its members as they were before it and others as after, as separate reads
   may ([the document model](../decisions/document-model.md), "Atomic WriteBatch within one
   database"; [database scope](../decisions/database-scope.md)). What it never does is
   return a member in its new state before the position: a take does not accept a stamp
   above the position, so a member in its new state is returned only once the position of
   the publication is published. A search that begins at or after the position finds every
   member in its state after it. A step pays nothing for this beyond its takes.
9. **Offset and Limit.** Offset is linear in the matches it passes over, which are
   remembered and counted once; Limit ends the walk after its last entity, and one more look,
   which copies nothing, says whether a match follows.

Nulls are last in the index order, and a walk in reverse is its exact mirror, so a null
comes first there (the owner's decision of 21 November 2026). The default of a query, nulls
last in both directions with an override for each key ([queries](../decisions/queries.md),
Q07.3.2), is the query layer's to build over the two regions.

What a walk remembers is managed memory of the search alone. The engine holds no reference
to it, and it points at nothing of the engine's, so a search that is abandoned leaves
nothing behind. Against `ReadMemoryLimit` count the keys it has returned ("The keys a read
has returned", below), the arrays of its two entries, the one it stands after and the one a
step stages, and, for `Find` with options, the bytes its answer holds, the first entity
included. A step detaches the entry of the entity it is about to return into the staged array,
and the commit after the build swaps the two.

An ordinary lazy walk allocates the search object, the entities it returns
and, when it needs to remember keys, its `WalkProgress`. The set grows
as in an enumeration. A walk that needs a detached position keeps two
byte arrays for it (`WalkAllocationTests`). A lazy full-key search over
an integer or Guid primary key that stops at the first of many matches
allocates the search, that entity and a 40-byte record of its key.

A position may be larger than one managed array because it copies
every shared text part. Count the aggregate in 64 bits. Only a position
above `Array.MaxLength` needs a directory of segments. Keep each part
whole. The current position stays valid while staging a different one,
even when changing storage form. A failed build never publishes a staged
position. Charge all simultaneously live buffers, directory references
and held results before growth under `ReadMemoryLimit`. Resume with the
same (key, identity) order through branches and leaves in both directions.

## A set of values

A key can give one of its leading fields several values, any of which matches
(`IndexKey.In`, `ThenIn`). The search is then an ordinary search for each of the values, one
after the other: the step above, unchanged, over the key with that value in the place of
the set (`Engine/Sets/SearchByKeys.cs`). It is not one walk from the first value to the
last, which would look at every entry between two of them. A search by any other key pays
one test for it, whether its key has a set.

A set in which one value is left, however often it was given, is no set: when the key is bound, in
`Find` and in a condition alike, it gets that value in the place of the set
(`Engine/Indexes/IndexKeys.cs`). So the search takes the steps of the search by that value and
counts the same against `ReadMemoryLimit`. To make and bind the set costs 0.2 to 0.3 µs and 144
bytes more. What follows is about two or more different values, or none.

1. **Its values.** `Find` binds the values to the field, sorts them and keeps one of those that
   are equal, all before the first step (`Engine/Indexes/ValueOrder.cs`). The order is that
   of the entries ("Entries and their order"), never that of the stored bytes, which differs
   for a negative number, for text beyond ASCII or without case and for a composite
   reference; a null is last. The fields before the set are equal in every match, so the
   values from first to last, each walked in the order of the index, give the order of the
   index, and from last to first, each in reverse, its exact mirror.
2. **From one value to the next.** The search goes on only from a step that found nothing
   more, so an entity whose build failed, the last of a value too, is read again first. It
   then forgets where it stands and the end a step saw, which was the end of that value. A
   walk that went on from the old place would return what lies between the two values, and a
   search by a full key would miss the entities of the next value with a lower identity.
   What counts for all values stays: the keys returned, the Offset left and what is spent of
   the read limits. So an entity that a write moves from one value to another comes once at
   most, and one moved to a value already searched may be missed, as any entity that does not
   keep its indexed values may.
3. **The end.** Each value ends as its own search would: by the full key of a unique index at
   its entity, but not for a null among the values, which many entities may have. The search
   ends after its last value, and an empty set ends at the first step. When the Limit is
   reached, the look for one more match goes on through the values left.
4. **Memory.** The values count against `ReadMemoryLimit` from the first step, 32 bytes each,
   the equal ones included, and 24 for their array. The search therefore makes what it
   remembers (`WalkProgress`) at its first value, not at the first entity that needs it. It lets go
   of the values with the rest, at its end, on `Dispose` and when it is refused. It allocates
   nothing for each value beyond those 32 bytes (`ValueSetAllocationTests`).
5. **A child that loads again.** A search takes the index of the load it begins in and holds it to
   its end, for every value. So a reload ends it at its next step with `Unavailable`, also
   when that step would begin a value, and values bound before the reload are never looked
   for in the new data. An enumeration begun after the reload is a search of its own.

## The beginning of a text

A key can ask for the texts that begin with a given one, on a field or on a member, where a range could stand
(`IndexKey.StartsWith`, `ThenStartsWith`). It is walked as a range whose two bounds are that text.

1. **Its ends.** The lower end is the text itself, before every entry of it. The upper end is the same text after every
   entry of it, and to that end an entry whose text goes on after it is equal (`SearchKey.EndsBeginning`). In the order of
   the index the texts that begin with one text follow it at once and lie together: by code units, by the bytes of UTF-8
   as the comparison turns them, and without case by the code units of the mapped texts. So what lies between the two ends
   begins with the text, and nothing else does. Every text begins with the empty one, and a null is no text.
2. **No end is computed.** An application that builds such a range needs the first text that no longer begins with the
   given one, and has to find it by the order of the index. After a text of U+FFFF alone there is none. The engine needs
   no such text.
3. **Where it is asked.** The comparison of two texts says of a text that ended whether the other one goes on
   (`ValueComparer.LeftEndsFirst`), as a number of its own among the results below zero. `IndexOrder.CompareKey` asks the
   search key whether it ends a beginning only when it has that number. So any other search pays one comparison with a
   constant for each comparison of keys that differ, and the order of two entries knows nothing of a beginning.
4. **What is read.** Under Ordinal in UTF-8, of a text that lies in one place, the bytes as far as the shorter one goes.
   A beginning above 256 bytes and a text in chunks are read by pieces of 256 code units there too, as every text is without
   case and in UTF-16: at most one piece further than the beginning goes. Without case, lengths in bytes say nothing, since a
   letter can take more bytes in one case than in the other. No text is copied.
5. **A condition** by a beginning over members compares one key with the entry of each member, since both ends are the same
   text (`SecondaryIndex.HasMemberWithBeginning`). Over fields it compares the two ends, as for a range: an entity is asked
   once, and a test there would be paid by every condition.

## A count

`ILatticeIndex.Count` is a search that returns nothing (`SearchByKeys.Count`): it passes over every match as Offset does,
and asks whether one follows when there is none left to pass over. So a match is taken by its stamp and held against the key
and the conditions as ever, and no entity is copied. The round of 256 entries, the read limits, a close, a fault and a child
that loads again hold as they do for a search.

1. **Each once.** A count remembers the keys of the entities it counted, as the search by the same key does ("The keys a
   read has returned", below). It does so for a full key too, by which an entity has one entry: a write that deletes an
   entity and creates it again puts another root, with the same key, ahead of the count.
2. **A value of a unique index** has one owner at most, but while a batch moves the value the index holds the entries of two
   entities. A search by the value ends at the entity it returns or passes over by Offset ("The search by a full key",
   above), so the value counts one at most, and the count needs no rule of its own. When it is the only value the count
   looks for, nothing is remembered. With a set of values, what one of them counted is remembered for the others, since a
   write may move the entity from one to the next.
3. **The cost** is linear in the matches. The tree keeps no counts of what lies below a node.

## Conditions on several indexes

A search can be given conditions, each a key of an index of the same entity type that an entity
has to match as well (`ILatticeIndex.Condition`). It is still a search of the one index `Find` is
called on, by its key or by each value of its set (`Engine/Sets/SearchByKeys.cs`). Its step only
checks more before it copies an entity. No other index is descended, and no entry of one is read.

1. **What is checked.** The step takes a root by its stamp and holds it against the key of the walk,
   as ever. Then, before it looks at the keys returned, at the Offset or at the copy, it holds the
   same root against each condition: it writes the entry this root has in the index of the
   condition, and that entry has to lie between the two ends a walk of the key would have
   (`SecondaryIndex.HasOneOf`, `IndexWalk.SideOf`). So a condition accepts exactly what a search
   through its index alone finds, a null included. The entry is written under the identity of the
   entity; under none it would equal the end before every entry of a value, and an upper bound
   that is excluded would let it in. The values of a set are sorted, so halving finds the one.
2. **One state.** The root that is checked is the root that is copied. Every entity returned
   therefore matches everything in the state it is returned in, wherever the trees stand by then.
3. **A rejected entity** is as one without the key. Offset does not count it, it does not make
   `HasMore` true, and it is not remembered, so an entity that a write makes match ahead of the
   search is returned. It allocates nothing (`RejectedEntitiesTests`). A round of a step ends after
   256 entries at most, rejected ones too, so the time limit, a close and a reload are seen in the
   middle of a long run of them, and after one entity when the members it looks at are very many
   ("How a range is walked", 7).
4. **What is promised.** An entity that keeps its values in the index of the search and matches the
   conditions throughout is returned, once. An entity may be missed when a write moves it in the
   index of the search to a place the search has passed, or when it does not match at the moment
   the step comes to it.
5. **Memory.** The values of the set of a condition are bound and sorted once, when the condition is
   made, and its searches share them. Each search still counts them against `ReadMemoryLimit` as
   those of its own key, 32 bytes each and 24 for the array, for as long as it holds them. A
   condition of one value counts nothing. The search remembers from its first step on, also when its
   key has no set.
6. **A child that loads again.** A condition knows the place of its index in the entity type and
   nothing of its data. A search takes its own index and those of its conditions together, from the
   table of the load it begins in, so they are never of two loads. A condition belongs to the entity
   type and the open database that made it, which the engine knows by one object that every set of
   that type shares and that outlasts a load (`Engine/Sets/SetOperations.cs`).
7. **Any other search pays nothing.** The step is compiled for each kind of copy, and a search with
   conditions has one of its own (`Engine/Entities/MatchingCopy.cs`). The step asks the type of the
   copy whether it has conditions, and the JIT answers that when it compiles the step: the machine
   code of an ordinary step is what it was without conditions.

The search looks at every match of its own key, so its cost follows the index it is called on. Two
conditions that each match many entities and together match few stay slow whichever is walked. One
index over the fields of both is the answer there.

## An index over the members of a collection

A part of an index may go through one List, Set or Map, by the word `"Element"`, `"Key"` or
`"Value"` after the field of the collection ([index
access](../decisions/index-access.md#selected-explicit-declared-index-access)). The tree, its
nodes and the form of an entry are those of any index: the key by its values and the identity of the
root entry, a hint that is checked against the root. What differs is how many entries a state gives,
what a write does to them and what a search looks at.

A *member* is one element, or one key with its value, named by its place in the collection of one
root, an Int32. A root never changes once it is prepared, so a place names the same member until the
root is freed, also when compaction moves its blocks. The parts of a key that go through the collection are
read from the record of one member (`Storage/Roots/MemberReader.cs`), the others from the root. A
text of a member above 64 bytes lies in the text table, as the text of an indexed field does, so
the entry and the member share it.

1. **The entries of a state.** One for each different key, and none for an entity whose collection is
   absent or empty. Members equal by the order of the index are one key, twice in a List, in another
   case or as 1.0 and 1.00; the entry has the spelling of one of them.
2. **What a write changes** (`Engine/Entities/ChangePublisher.Members.cs`,
   `Engine/Indexes/SecondaryIndex.Members.cs`). When both roots have the same collection, by its
   descriptor and, for one that lies inline, by its bytes, and equal fields of the entity in the key,
   nothing changes, which is known from one member. Otherwise the members are compared place by place,
   which ends at the first difference, and if there is one the places of each state are sorted by
   key. A key in one of the two lists alone came or went; a key in both is no change, so the tree is
   never asked for an entry it holds already. Another order of a List or another spelling of an equal
   key therefore changes no entry, and no entry is rewritten. Another value in a field of the entity
   that stands in the key moves every entry of the entity.
3. **The memory of a write.** What came and what went is kept with the prepared change as places, 4
   bytes for each member, charged to the budget. The entries are written at the publication, each
   once, from the root they belong to. The arrays go back when the change is published, withdrawn or
   refused.
4. **A search** meets an entity at each of its matching entries, and returns it at the first. So it
   remembers from the first entity it returns or passes over by Offset, since the next entry may be one
   of the same entity; a key that gives every field meets an entity once at most and remembers as any
   search does. The step asks first whether an entity was returned; then the conditions; and last, since
   the members can be many, whether one of the current root has the key of the very entry it stands at, and
   not merely one the search looks for, so that the entity comes at the place of a key it has. An entity
   the conditions rejected is not remembered, since a write may make it match, and they are asked again
   at each further entry of it. Within a step they are asked once for entries that follow each other while
   the stamp of the entity stays the same, so a run of them costs one look at
   its members. The step is compiled apart for such an index (`Engine/Entities/MemberCopy.cs`), chosen by one
   test when it begins, so the step over an index over fields is what it was.
5. **The reverse is no mirror.** The first matching entry of an entity from one end is not the last from the
   other, so the two directions may return the same entities in orders that do not mirror each other.
6. **A condition** accepts an entity when one of its members gives an entry between the two ends of its key. The
   ends are written once for an entity, then the entry of each member is compared until one fits. A key that gives
   every field one value has no need of ends: it is written once and compared with each member where it lies, with
   no entry written. Of a set of values each member finds its own by halving. The beginning of a text takes one
   comparison for a member ("The beginning of a text", 5, above).
7. **The place of an index in its entity type.** The indexes over fields stand first, in the order of
   their declaration, and those over members after them (`EntityTable.PlainIndexes`,
   `EntityTable.MemberIndexes`). The masks of a write count the former alone ("The entries of one
   write"). What a write does to an index over members is kept beside them, and a publication has two passes more for it:
   the new entries of every change after those of the other indexes, and the old ones before those of the others
   ([the write path](write-path.md#how-a-publication-is-made)). One test for a publication leaves both out in a database
   without such an index.

**The most entries.** An entity can give such an index any number of entries, so the number of entities does
not bound them. The index counts the entries it holds and those reserved for writes, and refuses a write
that would take them above the length of the longest array of .NET, 2,147,483,591
(`SecondaryIndex.TryReserveEntries`): what was written could not be sorted in one array when the database is
opened again. The write is refused as one without memory is, with `WriteRejected` and `Memory`. The
smallest entry takes 16 bytes, so an index comes there at some 32 GiB of its own. An open counts
otherwise: a build has a place for every member, equal ones of an entity too, and refuses more than that
array holds in the same way. So entities whose members are mostly equal to each other can be written and not
opened, once they have more members than that in all; the build of such an index would take more than
50 GB beside the data.

**The reserve for one delete** grows with the most members one entity has:
[storage and maintenance](storage-and-maintenance.md#the-memory-budget), "The reserve for one delete".

**A build** writes an entry for every member, sorts them and leaves out the repeated ones of an entity
("The build after a load"). It needs the sorted entries of one index beside the data, at least 16 + 8 bytes
for each member, 24 MB for 50,000 products of 20 words. So a database written within a limit may need a
higher one to open.

## The keys a read has returned

An enumeration, and a search that more than one entity can match, returns no entity twice. It
remembers the primary key of each entity it has returned, a search also of each it passed
over by Offset, and passes over an entity whose key it remembers
(`Engine/Entities/ReturnedKeys.cs`). How an enumeration meets every entity is in the [arena
protocol](arena-protocol.md), "An enumeration"; when a search begins to remember is in "How a
range is walked", 5, above.

**Why the key.** The key identifies an entity across everything a read can meet. An entity
deleted and created again under its key has another lifetime, often in another root entry or
under another generation of it. A growth of the primary index places every entry anew. A
write that changes an indexed value gives the entity another entry in that index. Keys that
the comparison of their field holds equal are one key, so a String key created again under
another spelling, where the comparison is without case, is not returned again.

**What is held of a key.** An integer as its 64 bits; a Guid as its 16 bytes; a String as
its text, copied out of the root as UTF-16 code units; a composite key as all its parts in
the order of the primary key, the fixed ones and the length and the code units of each text.
So the set owns its memory and holds no pointer to an arena block.

**The places.** An open-addressing table with linear probing: a power of two of places, 16 at
first, at most three quarters of them taken, doubled when a key would take more. A key goes to
the place the low bits of its hash give, or on to the next places while they are taken. The
hash is the one of the primary index: an enumeration takes it from the entry of that index it
found and hashes no key, while a search meets an entity through another index and hashes the
key its root stores, for every match once it remembers any. A growth of the table hashes the integer and Guid keys again,
by the function of the index, and finds the hash of any other key in its place. A hash only
names candidates; the keys are compared, part by part and by the comparison of each text.

- An integer key takes a place of one word, the key itself, and a Guid one of two, its
  halves. A place of 0 is empty, and the key whose words are all 0, the integer 0 or the
  empty Guid, is held apart by a flag.
- A String or a composite key takes a place of two words: its hash with its length in code
  units, then where its text lies, plus one, so that no place of a key is empty.

**The text.** The code units of the keys lie one after the other in chunks, each key whole in one:
the first chunk of 256 code units, each next one twice the last up to 32,768, and one as
long as the key for a key longer than that. A key that does not fit what is left of the last
chunk begins a new one, and the rest of the last one stays unused. A composite key too large
for one array has segments instead of a flat chunk, each holding whole parts. Its place
records the length 0, since each segment stores the length used of it. The size of a key is
counted in 64 bits.

**How many keys.** The table of root entries admits fewer than 2^31 entities, and three
quarters of 2^32 places hold that many keys. Every count of keys and places is 64 bits wide.
The places lie in pages of 2^20 places, each an array of its own, so there are at most 4,096
pages of at most 2^21 words, far below the largest array; a table of one page or less is one
array of just its places. The list of the chunks grows by doubling up to the largest array.

**Room.** Room is made outside the protection of reads, so that nothing large is allocated
while a read holds back what writes retire. A step inside only asks whether a key has room.
When it has none, the step leaves the protection, the room is made, and the step enters again
and reads the entry anew.

**What counts against `ReadMemoryLimit`.** The bytes of the elements of the arrays, as they
are allocated: 8 bytes a place for an integer key and 16 for any other, 2 bytes a code unit of
the chunks, and 8 bytes a reference of the lists of pages, chunks and segments. The headers of
arrays and objects are not counted. So the places take 10.7 to 21.3 bytes a key for an integer
key and 21.3 to 42.7 for any other, as the table fills between two doublings, and the text of a
key comes on top. An enumeration remembers nothing else; a search also remembers where it
stands ("How a range is walked", above). Room is counted before it is made, as the most that is live
at once while it is made ([queries](../decisions/queries.md), Q07.1.1). It is made in three
moments, in this order, and the count is the largest of the three, each with everything else the
set holds then:

1. The places double, the old ones beside the new until every key has moved.
2. The list of chunks grows, the old list beside the new until its references are copied.
3. The chunk is taken.

**Staged, then committed.** A step stages the key of the entity it is about to return, copying
its text into the room made for it, and the read commits the key once the entity is built. A
build that fails in the code of the application, in a constructor or a setter, so leaves the
key unremembered and the entity to a later step. What is staged and not committed is
overwritten by the next stage, and its chunk, if it took a new one, is used again or replaced.

## The build after a load

A child that loads and catches up, and a master that replays its journal, keep no
secondary index while they do: a root they place and a change they apply decide and
reserve nothing for an index. Before the node is ready, under the lock of the writes, each
index is built once from the live roots, in the shape of the B-tree build of PostgreSQL
(`nbtsort.c`). Tarantool's memtx likewise builds its secondary keys by a sort after it
recovers a snapshot, and SQL Server In-Memory OLTP rebuilds its indexes on recovery
instead of storing them.

- The entry of every live root of the entity type is written into scratch of managed
  memory charged to the budget, and the entries are sorted in the order of the index.
  Entries that already lie in order, as those of a key that grows with the inserts do,
  are found so by one pass and not sorted.
- One pass from the left writes the tree. A leaf takes every entry that fits it. A
  complete node waits for its parent with the first entry below it, which becomes the
  separator before it; when the separators waiting at a level no longer fit one node,
  those nodes get their parent, which waits one level up.
- The right edge is finished last, from the leaves up, and the one node of the top level
  is stored as the root. The last node of a level may have a single child, as an inner
  node that lost the others has; the root has two at least.

The tree is one that inserts could leave: nodes written whole in their format, the
references of their shared keys taken, every leaf but the last full and without a record
of a run, the pool told of every node and its base moved to the tree. No reserve is
taken: the first preparation that touches the index takes it, as for an index no write
touched. Then each unique index is walked once in order, each entry compared with the last
one before it that has no null part. A value held twice fails the open: on a child as a
protocol failure, on a master as a journal that holds no valid committed prefix. The
values are checked on the final state only; every state a journal holds was checked by the
master that wrote it.

A refusal, by the budget for the sorted entries or by the arena for a node, frees what the
build took and fails the open as a refusal of a load does. The scratch holds one index at
a time: its entries and 8 bytes for the place of each.

For 100,000 users of the reference fixture with its three indexes, compared with the
engine that kept the indexes root by root: a child's load (`child-load`) and a master's
reopen from a journal of 1,000 batches of 100 users each allocate 9,852 index nodes, the
nodes of the trees, in place of 314,356 and 1,048,752, most of them copies that a later
insert on the same path replaced; the trees hold 9,852 nodes in place of 10,224. Both
compare entries 2,014,194 times in place of 4,007,935; two of the three indexes arrive in
order, and without the check for that the build would compare 4,597,837 times. The scratch adds 11.7 MiB to the managed
memory allocated during the load. Timed on a shared workstation in three rounds that
alternate the two engines, a child was Ready in 0.43 to 0.55 of the time and a master
reopened in 0.35 to 0.45 of it.

## A child

Nothing derived travels to a child. A child builds its indexes once, after it has loaded
and caught up and before it is ready (above); and it keeps them while it follows, with the
order of a transaction above. An entry its stream contradicts, one to insert that the index
holds or one to remove that it does not, is a divergence: the publication fails, and the
child is faulted as on any failed publication.

A child checks no unique value while it loads and catches up: the roots it copies may
reflect different positions of its master, so two of them may hold one value for a while.
At the position it becomes ready at, before it is ready, it builds its indexes and walks
each unique index once in order; a value held twice is a protocol failure, and the open
fails. From then on a transaction it receives is checked on the state it leaves,
as the changes of one publication are (above): its effects may exchange values, or take
a value another of them frees, and one that would give a value a second owner stops the
child as a protocol failure does, before anything of the transaction is published;
nothing is repaired.

## What the structure does not do

- No posting lists: an entry names one entity, and the key repeats in each entry of a run.
- No counts per subtree: Offset and a count are linear in the entries they pass.
- No suffix truncation and no prefix compression: a separator is a whole entry.
- No run of descending keys: an entry placed before the one the last insert of its leaf
  placed is treated as random, and descending keys split leaves in the middle.
- No links between leaves: the next leaf is a new descent at the fence.
- No merge of inner nodes.
- No fill factor: a build fills leaves and inner nodes whole, as appends fill them.
- No change in place: every change of a published node but one child address is a copy.
- No move of a node: compaction does not move index nodes in this milestone.

## Sources

The design follows these, read under their licences; no code is ported, so
`THIRD-PARTY-NOTICES.md` gains nothing.

| Source | What was taken | What was not |
| --- | --- | --- |
| LMDB, `libraries/liblmdb/mdb.c`, OpenLDAP Public License 2.8, commit `74dd6c3ec648c31857fe0a100f11c2a34619e2d7` | Copy a page before it changes (`mdb_page_touch`); a split that keeps the left page full when the new entry goes last (`mdb_page_split`); rebalance below a quarter of fill (`mdb_rebalance`); pages freed only after the oldest reader that could see them has left (`mdb_find_oldest`); the comparison chosen once for a database (`mdb_default_cmp`), here once for an index | The copy of the whole path to the root and the meta page as the point of commit: here one aligned store of an address is the publication, so only changed nodes are copied. Its page format |
| ROWEX: V. Leis, F. Scheibner, A. Kemper, T. Neumann, "The ART of Practical Synchronization", DaMoN 2016, section 4 | Readers take no lock and check no version; a node that changes is built privately and published by one atomic store of its address; the replaced node is retired to an epoch | The radix tree itself, which needs keys whose bytes compare in the order of their values: a second definition of order beside the comparison service |
| LeanStore, `backend/leanstore/storage/btree/core/BTreeGenericIterator.hpp`, MIT, commit `fcb64bf39cf69c435173f76e062cbb305a9a998f` | The next leaf found by a new descent at the fence, the same way forwards and backwards, without links between leaves | Fences stored in each node; optimistic versions and restarts |
| RFC 3629, UTF-8 | That the bytes of UTF-8 sort as code points, from which the one turn against the order of UTF-16 code units follows | — |
| DuckDB `string_t`, `src/include/duckdb/common/types/string_type.hpp`, MIT, commit `aa87a115e8ad8affc3a4ee2e373525cbb2c6efd8`; the binary view of Apache Arrow, Apache-2.0 | The form of a prefix beside a shared key, measured in the engine | Not taken |
| PostgreSQL nbtree, `src/backend/access/nbtree/nbtsplitloc.c`, PostgreSQL License, `REL_17_STABLE` at commit `9ae6f45c3780b07350af293fcfcaaafadc5d263a` | The split after the new item, which puts the new entry last in the left part (`_bt_afternewitemoff`), here the first part of a split at the insert point; the rightmost page with a rule of its own; the decision taken at the split from cheap evidence, so that a wrong guess costs one uneven split | Its conditions: an index of more than one part whose entries have one narrow width, which no index of the fixture meets. Adjacent heap TIDs as the evidence of recency: an identity here is a slot reused after a delete. The fillfactor, and the sort of candidate split points |
| PostgreSQL nbtree, `src/backend/access/nbtree/nbtsearch.c`, PostgreSQL License, `REL_17_STABLE` at commit `9ae6f45c3780b07350af293fcfcaaafadc5d263a` | A pivot made between two keys carries a heap TID truncated to minus infinity, so that a search for the second key, which omits the TID, compares above it and descends right (`_bt_compare`); here the edge identity below every one in the separator of a split | The truncation of key attributes, which would shorten a separator: suffix truncation is not part of this design |
| PostgreSQL nbtree, `src/backend/access/nbtree/nbtsort.c`, PostgreSQL License, `REL_17_STABLE` at commit `9ae6f45c3780b07350af293fcfcaaafadc5d263a` | The build of a B-tree from sorted entries in one pass (`_bt_load`, `_bt_buildadd`): leaves filled from the left, the first key of each new page going up as its separator into the open page of the level above, the right edge finished last (`_bt_uppershutdown`) | Its fill factor, which leaves room in leaves and inner pages: here both are filled whole. The truncated pivot (`_bt_truncate`), the spool on disk and the parallel sort |
| InnoDB, from its documentation alone, since its code is under the GPL and was not opened: the MySQL 8.4 Reference Manual, "Physical Structure of an InnoDB Index"; J. Cole, "The physical structure of InnoDB index pages", 2013 | A record in each page of the place of its last insert and of the inserts in one direction, so that neighbouring leaves follow their runs apart; the split at the insert point | The direction decided from two inserts; runs of descending keys; the free sixteenth of a page; the full page left as it is when a split falls at its end |
| MySQL Bug #110412 and Bug #67718, InnoDB | From #110412, the threshold on the count of consecutive inserts that it proposes, so that random inserts do not split at the insert point; from #67718, the chain of pages of one record that a full page left as it is makes, so that here that page is rewritten with no record | — |

The study read also the skip lists of LevelDB (BSD-3-Clause) and RocksDB (Apache-2.0),
the adaptive radix tree of DuckDB, the synchronization of ARTSynchronized (Apache-2.0),
nbtree of PostgreSQL, `OrderedMultiMap` of `Arc.Collections` (MIT) and `ImmutableSortedSet`
of .NET (MIT); the prototype's [README](../../src/Prototypes/SecondaryIndexComparison/README.md)
names their commits. Of them only nbtree of PostgreSQL is part of the design, by its split
after the new item, its pivot between two keys and its build from sorted entries in the table
above.
