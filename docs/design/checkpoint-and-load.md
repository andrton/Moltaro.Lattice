# Checkpoint from the arena and fast loading

The design of the saved base and of loading that the
[owner's decision of 14 December 2026](../decisions/checkpoint-and-journal.md#one-root-image-and-a-checkpoint-from-the-arena)
calls for, after a study of established systems. **[E]** marks established practice,
**[O]** a choice of our own. The checkpoint, the base in PostgreSQL and recovery from it
are built. Of fast loading, the presizing of the primary tables and the bulk build of the
indexes are built; the rest is planned, and the text says so where it is.

## Checkpoint

The shape is the fuzzy checkpoint of ARIES **[E]**: a root plays the role of a page,
its last mutation sequence that of the page LSN, and the base table that of the data
file. A consistent read view (Tarantool, VoltDB, a Redis fork) would need copy-on-write
or delayed freeing in the arena; building the base from the log (Hekaton) would bring
back the decoding the decision removed. A full snapshot rewrites everything each time;
a set of changed roots writes only what changed, which suits hot data changed now and then.

1. Under the writes lock, take the published sequence P, the end of the used slots of
   the root table, and what the base is missing: the journal bytes since its position
   and the stored root IDs of the roots deleted since. **[O]** The changed roots are not
   kept in a set: a root whose last mutation sequence is past the position has changed,
   so the checkpoint finds them by a scan of the root table, and a write records only
   the ID of a root it deletes.
2. Copy each changed root's image under the protection of reads, as a capture does.
   An image newer than P is allowed. Under the writes lock again, take the IDs deleted
   meanwhile and the new end of the used slots; copy the slots between the two ends,
   which writes after P filled, and remove the rows of the deleted IDs. A root copied and
   then deleted before the IDs were taken is left out of the save that removes it: a save
   never stores a root whose row it removes, so a store may apply the two in any order.
3. Write in bounded PostgreSQL transactions, each of at most 1,024 roots or 4 MiB of
   images and 16,384 removals. Move the checkpoint position to P only after the last of
   them committed: the position is written last, as every system studied does. After a
   crash between batches, newer rows lie under the old position, and replay from it with
   the skip rule below is still exact. The deleted IDs are forgotten only after the
   move: a checkpoint that fails leaves them, and its journal bytes, missing again, and
   is started again after a pause that doubles from 100 ms up to the age trigger.
4. Every checkpoint transaction checks the leadership number, as a journal commit does,
   so a master that lost the store cannot write older images over a newer master's rows.
   Saves and moves take effect in the order the checkpoint makes them: once a save or a
   move follows one whose reply was lost, that earlier transaction can no longer commit,
   even when the network delivers it to the store later, so a removal never misses a row
   that save would commit afterwards. A store that only waits for a transaction still open
   does not keep this rule; it has to refuse one that arrives late.
5. A checkpoint starts once `CheckpointJournalBytes` (64 MiB by default) of journal were
   written since the position, or `CheckpointAge` (five seconds) after the oldest change
   the base is missing; both are options of the instance, validated when it opens. After
   each transaction it pauses as long as the transaction took, so it never holds the store
   for more than half the time and journal commits are not starved (Tarantool's
   `snap_io_rate_limit` is the precedent **[E]**; **[O]** a share of time instead of a rate
   needs no figure of the disk to tune).

Recovery loads the base, then replays the journal after the position. An entry whose
root already holds an image at or past its sequence is skipped; a write batch that
straddles the position is applied whole, with the members already in the base skipped.
A damaged image fails recovery; it is never skipped. The position is saved with a state
that names the layout version, the fingerprint of the catalog, the last stored root ID
and the root count of each entity type at P: a base saved for another catalog or by
another layout fails recovery too, and the counts size the primary tables before the
first image is placed.

## Base in PostgreSQL

- One row per root, keyed by (type id, key) **[E]**, holding the stored root ID and the
  image with a header of its type, root ID, last mutation sequence and place in a write
  batch, sealed by a SHA-256 over both. The layout version and the schema fingerprint are
  saved once, in the state of the position. A key longer than 2,048 bytes, about the
  third of a page a B-tree entry may hold, is keyed by the SHA-256 of its canonical form
  **[O]**; a first byte tells the two forms apart, so a short key never equals a digest.
  The loader reads the key from the image.
- Writes are one statement per batch: `INSERT … SELECT FROM unnest(…) ON CONFLICT … DO
  UPDATE` with binary array parameters. COPY into a temporary table is not built; it
  would be taken only if measured faster. **[O]** Deletes are by stored root ID, which an
  index on it serves, not by key as first designed: the engine no longer holds the key of
  a deleted root when the checkpoint runs. A stored root ID is never reused, so a slot
  reused within one interval cannot leave the old key's row behind, and a removal never
  removes a later lifetime of the same key. The image column has no index and the table
  a fillfactor of 90, so updates can be HOT; the table vacuums after a twentieth of its
  rows changed.
- Saves and moves of the position run on a second connection of the provider, so that
  they neither wait for a journal commit on the connection of the leader nor delay one.
  That connection holds no advisory lock, so nothing ends a transaction sent on it before
  the server receives it. Its order rests on a fencing token instead **[E]** (the fencing
  token of Kleppmann, 2016, and of Chubby's sequencers): the row of the position holds a
  generation, each new connection for the base first advances it in a transaction that
  checks the leadership, and every save and move checks, after its check of the
  leadership, that the generation is still the one its connection took, locking the row
  until its COMMIT. A save whose connection was given up after a lost reply, and whose
  request the network delivers later, carries an old generation and rolls back; one still
  open on the server holds the row, and the advance of the next connection waits for it,
  at most the lock timeout of that connection. A session advisory lock for the base
  connection was the alternative; it was not taken, because it ends only once the server
  notices that the session of the old connection ended, while the token refuses the late
  transaction whenever it arrives.
- A master that takes the store advances the leadership number and reads the head in the
  next statement. The advance waits for a move of the previous master still open; a
  statement started before that wait would read the old position, behind partitions the
  previous master may drop after its move.
- Storage of the image was decided by measurement: `COMPRESSION lz4` **[O]**. Images of
  the reference fixture, about 190 bytes, stay inline in every form, and every form is
  the same. For images of 8 KiB and 64 KiB, read with a binary COPY, five rounds
  interleaved:

  | Form | Space, 8 KiB | Read time, 8 KiB | Space, 64 KiB | Read time, 64 KiB |
  | --- | --- | --- | --- | --- |
  | Default (pglz, out of line) | 1 | 1 | 1 | 1 |
  | `COMPRESSION lz4` | 1.34 | 0.59 | 1.11 | 0.59 |
  | `STORAGE EXTERNAL` | 2.73 | 0.56 | 2.99 | 0.54 |
  | Inline (`STORAGE MAIN`, `toast_tuple_target`) | 1.30 | 0.77 | cannot hold it | — |

  lz4 reads as fast as uncompressed storage in a third of its space.
- Load reads the images with one query in one stream, each copied into one buffer that the
  next reuses. A binary `COPY … TO STDOUT` gives each image as a new array: on the 102,000
  roots of the reference fixture the query read allocated 31.6 MiB in the whole open
  instead of 52.7, in the same time (five interleaved pairs, ratios 0.89 to 1.02). Ranges
  over several connections only if one stream becomes the floor.
- A save passes each key as the engine holds it; the statement forms the stored key, the
  first byte and the key or its SHA-256.
- The journal is partitioned by sequence range, 262,144 sequences a partition. A
  partition wholly at or below the position is detached with `DETACH PARTITION …
  CONCURRENTLY` and then dropped, after each move of the position, while the master still
  leads the store; `DROP` or `CREATE … PARTITION OF` on the parent would take an
  exclusive lock that stalls commits. PostgreSQL detaches only one partition of a table
  at a time, so a detach that stopped halfway is finished first.
- **[O]** Partitions exist half a partition, 131,072 sequences, past the committed one,
  so a commit never runs or waits for DDL: attaching takes a lock that `VACUUM`,
  `ANALYZE` or `CREATE INDEX CONCURRENTLY` on the journal also takes. The open creates
  what is missing, waiting as long as the open may. After a commit that leaves fewer, a
  task creates the next partition on the second connection, as a plain table with a
  matching CHECK that is then attached, in a transaction that checks the leadership.
- Statements on the second connection wait for a lock at most one second: a save or a
  move that gives up fails and the checkpoint is tried again; a removal or a creation
  that gives up is tried again after a later move or commit. Only if creations failed for
  the whole lead, 131,072 commits, would a commit find no partition and fail.

## Fast loading

The same loader serves a child and a reopened master.

1. **Pipeline [E].** One reader (PostgreSQL or the replication connection) feeds workers
   that do the pure work: digests, the structure check, key and text hashes, extraction
   of secondary keys. One placer allocates, resolves texts and inserts handles, since
   the arena, the text table and the primary table have one writer. Planned: today one
   task reads and places, in the order the images arrive.
2. **Presize [E, Redis].** The checkpoint position records the root count per type, the
   distinct text count and the image bytes; a master announces its root counts before a
   child's load. The primary tables are reserved once from the counts, on a reopen and on
   a child. Planned: reserving the text table and the arena the same way.
3. **Texts [E].** Workers deduplicate the texts of a batch; the placer looks up each
   distinct text once per batch. Planned.
4. **Indexes [E: Tarantool, PostgreSQL `nbtsort.c`].** Secondary indexes are built after
   placement: sort, fill leaves left to right, build upper levels bottom-up, publish the
   root once. A unique index finds equal keys side by side while it builds. Built.
5. **Parallel placement [O]** (regions of the arena or a text table per thread) changes
   who owns the allocator and is a separate design step, taken only if 1–4 miss the target.

## What to test

A crash between checkpoint batches; a delete, and a delete then a re-create of the same
key, between the position and the copy; a root deleted after its copy and before the
removals are taken; a handle reused within one interval; two spellings the key comparer
holds equal; a sparse update of a root missing from the base and of a newer image; a
write batch that straddles the position; a stale master's checkpoint refused; a save
that follows one still open on the server; a master that takes the store while a move
commits; a partition left pending detach; a commit into a new partition while another
session holds a lock on the journal; a layout change during a checkpoint (the position
stores the layout version and the schema fingerprint); a damaged image.

## Sources

ARIES (Mohan et al., TODS 1992); SQL Server In-Memory OLTP durability and recovery
(Microsoft documentation); Tarantool recovery, snapshot and `memtx_sort_threads`
(BSD-2-Clause); FASTER/Garnet recovery and Tsavorite state machine (MIT); Redis
persistence and `rdb.c` `RESIZEDB` (BSD-3-Clause through 7.2); VoltDB command logging;
SingleStore logs and snapshots; PostgreSQL documentation on TOAST, HOT, COPY,
partitioning, `ALTER TABLE … DETACH PARTITION CONCURRENTLY` and `nbtsort.c`
(PostgreSQL Licence). No code is ported.
