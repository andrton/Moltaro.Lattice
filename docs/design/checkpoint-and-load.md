# Checkpoint from the arena and fast loading

The design of the saved base and of loading that the
[owner's decision of 14 December 2026](../decisions/checkpoint-and-journal.md#one-root-image-and-a-checkpoint-from-the-arena)
calls for, after a study of established systems. **[E]** marks established practice,
**[O]** a choice of our own. Planned; nothing here is built yet unless it says so.

## Checkpoint

The shape is the fuzzy checkpoint of ARIES **[E]**: a root plays the role of a page,
its last mutation sequence that of the page LSN, and the base table that of the data
file. A consistent read view (Tarantool, VoltDB, a Redis fork) would need copy-on-write
or delayed freeing in the arena; building the base from the log (Hekaton) would bring
back the decoding the decision removed. A full snapshot rewrites everything each time;
a set of changed roots writes only what changed, which suits hot data changed now and then.

1. Under the writes lock, take the published sequence P and swap the set of roots
   changed since the last checkpoint.
2. Copy each changed root's image under the protection of reads, as a capture does.
   A root that is gone now has its row deleted. An image newer than P is allowed.
3. Write in bounded PostgreSQL transactions. Move the checkpoint position to P only
   after the last of them committed: the position is written last, as every system
   studied does. After a crash between batches, newer rows lie under the old position,
   and replay from it with the skip rule below is still exact.
4. Every checkpoint transaction checks the leadership number, as a journal commit does,
   so a master that lost the store cannot write older images over a newer master's rows.
5. A checkpoint starts on journal bytes since the position or on age (the accepted size
   and age triggers) and paces its batches so journal commits are not starved
   (Tarantool's `snap_io_rate_limit` is the precedent).

Recovery loads the base, then replays the journal after the position. An entry whose
root already holds an image at or past its sequence is skipped; a write batch that
straddles the position is applied whole, with the members already in the base skipped.
A damaged image fails recovery; it is never skipped.

## Base in PostgreSQL

- One row per root, keyed by (type id, key) **[E]**, holding the last mutation sequence,
  the layout version and the image. A key longer than a B-tree entry may hold (about a
  third of a page) is keyed by the SHA-256 of its canonical form **[O]**; the loader
  reads the key from the image.
- Writes are one statement per batch: `INSERT … SELECT FROM unnest(…) ON CONFLICT … DO
  UPDATE` with binary array parameters; COPY into a temporary table only if measured
  faster. Deletes are by key, so a handle reused within one interval cannot leave the
  old key's row behind. The image column has no index and the table a fillfactor below
  100, so updates can be HOT; the table gets its own autovacuum settings.
- Storage of the image is decided by measurement between keeping rows inline
  (`toast_tuple_target`), `COMPRESSION lz4`, and `STORAGE EXTERNAL`. The default (pglz,
  out of line) costs a TOAST index probe per root on load.
- Load reads with `COPY … TO STDOUT (FORMAT BINARY)`; ranges over several connections
  only if one stream becomes the floor.
- The journal is partitioned by sequence range. A partition wholly at or below the
  position is detached with `DETACH PARTITION … CONCURRENTLY` and then dropped;
  `DROP` or `CREATE … PARTITION OF` on the parent would take an exclusive lock that
  stalls commits. Future partitions are created as plain tables with a matching CHECK
  and attached. Maintenance DDL runs with a `lock_timeout`.

## Fast loading

The same loader serves a child and a reopened master.

1. **Pipeline [E].** One reader (PostgreSQL or the replication connection) feeds workers
   that do the pure work: digests, the structure check, key and text hashes, extraction
   of secondary keys. One placer allocates, resolves texts and inserts handles, since
   the arena, the text table and the primary table have one writer.
2. **Presize [E, Redis].** The checkpoint position records the root count per type, the
   distinct text count and the image bytes; a master sends the same before a child's
   load. The primary tables, the text table and the arena are reserved once.
3. **Texts [E].** Workers deduplicate the texts of a batch; the placer looks up each
   distinct text once per batch.
4. **Indexes [E: Tarantool, PostgreSQL `nbtsort.c`].** Secondary indexes are built after
   placement: sort, fill leaves left to right, build upper levels bottom-up, publish the
   root once. A unique index finds equal keys side by side while it builds.
5. **Parallel placement [O]** (regions of the arena or a text table per thread) changes
   who owns the allocator and is a separate design step, taken only if 1–4 miss the target.

## What to test

A crash between checkpoint batches; a delete, and a delete then a re-create of the same
key, between the swap and the copy; a handle reused within one interval; two spellings
the key comparer holds equal; a sparse update of a root missing from the base and of a
newer image; a write batch that straddles the position; a stale master's checkpoint
refused; a layout change during a checkpoint (the position stores the layout version
and the schema fingerprint); a damaged image.

## Sources

ARIES (Mohan et al., TODS 1992); SQL Server In-Memory OLTP durability and recovery
(Microsoft documentation); Tarantool recovery, snapshot and `memtx_sort_threads`
(BSD-2-Clause); FASTER/Garnet recovery and Tsavorite state machine (MIT); Redis
persistence and `rdb.c` `RESIZEDB` (BSD-3-Clause through 7.2); VoltDB command logging;
SingleStore logs and snapshots; PostgreSQL documentation on TOAST, HOT, COPY,
partitioning, `ALTER TABLE … DETACH PARTITION CONCURRENTLY` and `nbtsort.c`
(PostgreSQL Licence). No code is ported.
