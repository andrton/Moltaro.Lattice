# Checkpoint from the arena and fast loading

The design of the saved base and of loading that the
[owner's decision of 14 December 2026](../decisions/checkpoint-and-journal.md#one-root-image-and-a-checkpoint-from-the-arena)
calls for, after a study of established systems. **[E]** marks established practice,
**[O]** a choice of our own. The checkpoint, the base in PostgreSQL and recovery from it
are built, and so is the checkpoint of a graceful close. Of fast loading, a reopen reads
the base on a task of its own while it places it in runs, and the presizing of the primary
tables and the bulk build of the indexes are built; the rest is planned, and the text says
so where it is.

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
   the ID of a root it deletes. It lists it in pages of 1,024 IDs, the first held from
   open, while a page has room or the budget gives one within its limit. When neither
   does, the ID is not listed; `UnlistedSince` keeps the position of the oldest such
   delete that no checkpoint has taken, since the journal holds its ID, which every delete
   effect carries. So a delete never needs memory for this record, and recording it
   cannot fail. A delete replayed at open is listed, or sets `UnlistedSince`, the same way.
2. Copy each changed root's image under the protection of reads, as a capture does.
   An image newer than P is allowed. Under the writes lock again, take the IDs deleted
   meanwhile, `UnlistedSince`, which this take clears, and the new end of the used slots;
   a delete left unlisted after it sets `UnlistedSince` afresh. When the value taken is
   set, read the journal from it through the position of this take (`ReadJournalAsync`,
   `Journal.TryOpen`, as recovery reads it) in reads of 1,024 positions, each under the
   attempt timeout, which each entry it yields counts as progress, so that a read detects a stall
   however many entries it holds. Remove the IDs of the delete effects of each read in
   saves of their own before the next read begins: the provider saves and reads the base
   on one connection, so a save cannot run inside a read. With one delete in each entry,
   the IDs of a read fill one page of the record, the memory the record could not give
   them; an entry of more deletes than one save removes is removed in several. A read of
   entries with many deletes holds 8 bytes for each delete; when the budget refuses them,
   the checkpoint fails and is started again after its pause, and succeeds once memory
   frees. An entry that does not open fails the checkpoint and is never skipped. An ID
   both listed and read, or read again by the next checkpoint after one that failed, is
   removed twice, which is harmless: a stored root ID is never reused. Copy the slots
   between the two ends, which writes after P filled, and remove the rows of the deleted
   IDs. A root copied and then deleted before the IDs were taken or read is left out of
   the saves that follow: the roots the first pass holds wait until the IDs of every read
   are left out of them, so a save never stores a row that it or an earlier save of the
   checkpoint removes, and a store may apply the removals and the rows of a save in any
   order.
3. Write in bounded PostgreSQL transactions, each of at most 1,024 roots or 4 MiB of
   keys and images, which hold the key as well, and 16,384 removals. Move the checkpoint
   position to P only after the last of them committed: the position is written last, as
   every system studied does. After a crash between batches, newer rows lie under the old
   position, and replay from it with the skip rule below is still exact. The deleted IDs
   are forgotten only after the move: a checkpoint that fails leaves them, and its journal
   bytes, missing again, gives back the memory it charged, and is started again after a
   pause that doubles from 100 ms up to the age trigger. One that fails before its last
   save committed also gives `UnlistedSince` back, the older of the value it took and the
   current one, even when the saves of some of its reads committed: the next checkpoint
   reads the whole span again. Once its last save committed, every ID it read is in the
   base, and it gives back nothing, whatever the move does. **Invariant: no journal entry
   from a taken or current `UnlistedSince` on is discarded before a checkpoint that read
   it saved its removals.** A provider discards journal only at or below a position a move
   committed, a value is set above the base, and one taken is given back only before its
   move was sent. A call from which the store does not return is given up
   ([engine contract](milestone-1-engine-contract.md), "A call that does not return"), and
   its checkpoint has failed. What the call was lent stays charged until it returns, and it
   can hold a connection for as long. So a checkpoint that finds two such calls still out
   fails before it takes anything, and once one has returned the next that is due starts.
   The journal grows meanwhile. A move given up may still take effect: every save before it
   committed, so the base is then only further than the checkpoint knows, and the next one
   saves more than it has to.
4. Every checkpoint transaction checks the leadership number, as a journal commit does,
   so a master that lost the store cannot write older images over a newer master's rows.
   It also requires that the store holds everything this master saw confirmed, each commit
   and each transaction of the base, because a checkpoint copies only what changed since
   what was confirmed and forgets what it saved. A failover to a standby that was behind
   leaves the number as it was. Without a commit, rows of it in the base would lie past the
   end of the journal: no master could open that store again. Without a save or a move, the
   next checkpoint would move the position past changes that no row holds: an old value would
   return, and with the row of a deleted entity the store would not open. A checkpoint
   refused so is a failed one; the master becomes Faulted at its next write or its next check
   of the leadership, which require the same. No write is lost with a checkpoint: the journal
   of that store still has it, and the next open brings it back. A connection that ended with
   nothing lost is no reason to refuse. When the driver noticed the end before the next call,
   the checkpoint goes on over a new connection and repeats no save. Otherwise the call that
   meets the ended connection fails, and the next checkpoint saves again what changed since
   the last confirmed position. A new connection counts only once PostgreSQL has confirmed the
   transaction by which it advances the count, which lies behind every earlier one of the base.
   While a synchronous standby is away it has not, and the checkpoint fails and is started again.
   Saves and moves take effect in the order the checkpoint makes them: once a save or a
   move that follows one whose reply was lost, or one given up, has succeeded or changed anything, that earlier
   transaction can no longer commit, even when the network delivers it to the store later, so
   a removal never misses a row that save would commit afterwards. One that failed and changed
   nothing, for example without a connection, does not have to shut it out. A store that only
   waits for a transaction still open does not keep this rule; it has to refuse one that
   arrives late. Two statements are outside it and do no harm when they come late. The
   counting of a new connection advances the count once more, so that one later checkpoint
   can fail and the next one counts again. A removal of journal partitions takes only what
   the confirmed position covers, and the position never goes back.
5. A checkpoint starts once `CheckpointJournalBytes` (64 MiB by default) of journal were
   written since the position, or `CheckpointAge` (five seconds) after the oldest change
   the base is missing; both are options of the instance, validated when it opens. It
   keeps to the schedule of PostgreSQL's checkpointer **[E]** (`checkpoint_completion_target`,
   `IsCheckpointOnSchedule`): it should end within 0.9 of the interval to the next one,
   measured by both triggers. Between two transactions it naps 100 ms at a time while it is
   on schedule, that is while the share of its work done (the slots it has scanned) times
   0.9 is at least the share of `CheckpointAge` elapsed and the share of
   `CheckpointJournalBytes` written since it began; behind, it saves without pausing. So a
   checkpoint spreads its writes over the interval and leaves the store to journal
   commits, and under sustained writes it saves without pausing instead of halving its
   rate. A checkpoint of a close, or one a test starts, runs at once, as the shutdown
   checkpoint and the `CHECKPOINT` command do.
6. A graceful close of a Durable master does what the shutdown checkpoint of PostgreSQL
   does **[E]**: once no write and no other call to the store runs, it saves what the base
   is missing, without pauses, so that the next open replays no journal. A checkpoint the
   close finds running goes on without its pauses, and then a last one saves what changed
   after its position. If the close has to give up a commit, a lookup or a removal of receipts
   meanwhile, it ends the checkpoint in progress too. The last one is not tried beside a store
   that has just been silent: if the one in progress failed during the close, if the close
   ended a recovery or gave up another call, or while two calls of earlier checkpoints are
   out. Its own failure ends the close without an error: nothing is lost, since the position moves
   only after the last save and the journal behind it stays. It reads the arena after
   the close has refused new reads, under an entry into the protection of reads that only
   a fault refuses, and before the arena is freed. A master opened without background
   work, as some engine tests open one, saves nothing at its close.

Measured on `durable-reopen-graphs`, 8 callers inserting 100,000 graphs of about 3 KiB in
write batches of 100, each import beside an import with no checkpoint, on a shared
workstation whose import rates varied by a factor of two between rounds; nine imports
each, interleaved. With the earlier fixed pause, as long as each save took, the base
position stood at 199 to 408 of 1,000 entries when the writes ended, median 200. With
the schedule it stood at 446 to 626, median 458; the close, which saves the rest, took a
median 0.81 of its time before (0.34 to 1.64); the imports ran at a median 1.02 of those
beside them (0.88 to 1.27), against 1.10 (0.67 to 1.74) with the fixed pause, a difference
within the spread of the rounds. Besides the schedule, which lets a checkpoint take up to
0.9 of the interval by design, what keeps the base behind is that a root inserted while
a checkpoint runs is saved twice: by that checkpoint, in the pass between the two slot
fences or by its stamp past P, and by the next, since its stamp is past the position the
first one moved to. Step 3 keeps that pass. In two earlier experiments, three imports each,
a checkpoint without any pause left the position at 764 to 800 with the imports at a
median 0.93 of those beside it, and one without the pass at 596 to 808.

Recovery loads the base, then replays the journal after the position. An entry whose
root already holds an image at or past its sequence is skipped; a write batch that
straddles the position is applied whole, with the members already in the base skipped.
A damaged image fails recovery; it is never skipped. Recovery ends before the master is
Ready, so no caller and no child sees a part of it, and a failed recovery discards the
whole arena. An open whose provider does not return from a read gives the recovery up, and
the arena goes while the recovery may still run. The arena is freed under the lock of the
writes, and only after the token of the recovery has fired. So the recovery reaches what
the close lets go of only in a hold of that lock, and each hold looks at the token first.
The position is saved with a state
that names the layout version, the fingerprint of the catalog, the last stored root ID
and the root count of each entity type at P: a base saved for another catalog or by
another layout fails recovery too, and the counts size the primary tables before the
first image is placed. After the replay each entity type must hold its count at P plus
the inserts and less the deletes of the journal replayed, those skipped for a newer row
included, so a base that lost or gained a row that changes the count of its entity type
never opens. A substitution that keeps every count is not detected yet. Only a count after
the replay holds for a fuzzy base, whose newer rows the skip rule accounts for.

## Base in PostgreSQL

- One row per root, keyed by (type id, key) **[E]**, holding the stored root ID and the
  image with a header of its type, root ID, last mutation sequence and place in a write
  batch, sealed by a SHA-256 over both. The layout version and the schema fingerprint are
  saved once, in the state of the position. A key longer than 2,048 bytes, about the
  third of a page a B-tree entry may hold, is keyed by the SHA-256 of its canonical form
  **[O]**; a first byte tells the two forms apart, so a short key never equals a digest.
  The loader reads the key from the image.
- Writes are one statement per batch of at most 2 MiB of keys and images: `INSERT … SELECT FROM
  unnest(…) ON CONFLICT … DO UPDATE` with binary array parameters, a larger root alone in a
  statement of its own. A batch of more is a large save: it reports its progress at each
  stretch it sent and each statement that completed, as a large commit does
  ([milestone-1-engine-contract.md](milestone-1-engine-contract.md), "How a failure of the store
  ends"). COPY into a temporary table is not built; it
  would be taken only if measured faster. **[O]** Deletes are by stored root ID, which an
  index on it serves, not by key as first designed: the engine no longer holds the key of
  a deleted root when the checkpoint runs. A stored root ID is never reused, so a slot
  reused within one interval cannot leave the old key's row behind, and a removal never
  removes a later lifetime of the same key. The image column has no index and the table
  a fillfactor of 90, so updates can be HOT; the table vacuums after a twentieth of its
  rows changed.
- Saves and moves of the position run on a second connection of the provider, so that
  they neither wait for a journal commit on the connection of the leader nor delay one.
  So does a read of the journal for the base (Checkpoint, step 2), which may run while
  journal entries are committed; only the read of the open, before the first commit of
  the session, runs on the connection of the leader.
  That connection holds no advisory lock, so nothing ends a transaction sent on it before
  the server receives it. Its order rests on a fencing token instead **[E]** (the fencing
  token of Kleppmann, 2016, and of Chubby's sequencers): the row of the position holds a
  generation, which counts the transactions of the base. Each save, each move and each
  creation of a partition requires, after its check of the leadership, the count this master
  last saw confirmed, and advances it, which locks the row until its COMMIT; each new
  connection for the base first advances it in a transaction that checks the leadership. A
  save whose connection was given up after a lost reply, and whose request the network
  delivers later, carries an old count and rolls back; one still open on the server holds
  the row, and the advance of the next connection waits for it, at most the lock timeout of
  that connection. A session advisory lock for the base
  connection was the alternative; it was not taken, because it ends only once the server
  notices that the session of the old connection ended, while the token refuses the late
  transaction whenever it arrives.
- The same count shows a transaction of the base that a failover lost (Checkpoint, 4). A
  failover ends every connection, and a new one for the base, as the master that takes its
  store back, goes on only when the count is at least the one last seen confirmed; it is more
  when the reply of a transaction was lost. The master reads the row without a lock, and takes
  what it saw confirmed before it sends the read, since the base is saved meanwhile. The
  removal of partitions is not counted: the next move repeats one that was lost.
- A master that takes the store advances the leadership number, and enters its leadership
  and reads the head in later statements. The advance waits for a move of the previous
  master still open; a statement started before that wait would read the old position, behind partitions the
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
  instead of 52.7, in the same time (five interleaved pairs, ratios 0.89 to 1.02). On
  100,000 images of about 3 KiB, seven interleaved rounds of the read alone against the
  default reader: sequential access 0.92 and 0.95 (medians of two runs, rounds from 0.79
  to 1.08), a read buffer of 256 KiB 0.85 and 0.95, a binary COPY 0.91 with 328 MiB
  allocated, four connections reading a range each 0.19. The first three are within the
  spread of the rounds, so the plain reader stays. Ranges over several connections pay
  only together with a faster placer, since placing takes about as long as reading
  (Fast loading, 1).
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
  matching CHECK that is then attached, in a transaction that checks the leadership and
  counts as one of the base: a master that did not notice the loss of a partition would
  have every commit refused that reaches it.
- Statements on the second connection wait for a lock at most one second: a save or a
  move that gives up fails and the checkpoint is tried again; a removal or a creation
  that gives up is tried again after a later move or commit. Only if creations failed for
  the whole lead, 131,072 commits, would a commit find no partition and fail. The master goes on
  asking for it: once a minute it commits a state of its own, which needs no partition, and the
  creation is tried again after that commit. So writes are taken again at most about a minute after
  the partition can be created.
- Each use of the second connection is a turn, one at a time. A turn ends with its call or, when
  the call is given up, at its token. The connection goes with such a call, and the next turn
  opens one of its own, whose count shuts out what the call can still do. So a call that the
  driver does not end keeps neither a later save nor the next partition waiting.
- No call of the engine waits for the creation of a partition, so it has a bound of its
  own, the `Timeout` of the connection string: a creation whose reply is lost would keep
  the second connection, and with it every later save. Until that bound, 15 seconds by default,
  a save behind it fails at the end of its attempt and is tried again. When the creation had
  committed after all, the next one finds the partition and goes on after it.

## Fast loading

A child and a reopened master check and place a root the same way; the reader, the runs
and the overlap of reading and placing (1) are built for a reopen so far.

1. **Pipeline [E].** Built for a reopen as one reader and one placer. A task of its own
   reads the base into runs of up to 1,024 roots or 4 MiB of images, the bounds of
   a save without its keys, checking each row's digest and copying its image out of the driver's
   buffer; the opening task places a run under one hold of the lock of the writes and
   publishes it once, each root with its own last mutation, so every revision is kept.
   Two runs alternate, so the store sends one run while the other is placed: placed one
   after the other, a reopen was slower than one row at a time, which the store's
   streaming overlapped with placing. On the large-graph scenario
   (`durable-reopen-graphs`: 100,000 roots, 325 MiB of images), a reopen from the base
   took 0.82, 0.88 and 0.86 of a pure journal replay of the same roots against 1.06, 1.01
   and 0.95 before (medians of five, three interleaved pairs), with 47 MiB of managed
   allocation against 28.7, the room of the two runs; the base read alone through the
   provider took 0.53, 0.67 and 0.69 of the reopen, and placing measured about as long as
   reading. So the planned workers for the pure work (structure check, key and text
   hashes, extraction of secondary keys) and several read streams would each shorten a
   reopen little alone: the reader and the placer are now the floor together. Planned:
   the workers, and a child's load in runs. The journal is not placed in runs across
   entries: the skip rule of an entry depends on the state the entries before it left,
   and each entry is already one publication.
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
   who owns the allocator and is a separate design step. Planned: with what is built of 1, 2
   and 4, a real dataset of 440,646 roots reopens in 16 to 18 seconds on the measurement
   machine, which the owner accepted for S29.

## What to test

A crash between checkpoint batches; a delete, and a delete then a re-create of the same
key, between the position and the copy; a root deleted after its copy and before the
removals are taken; a handle reused within one interval; two spellings the key comparer
holds equal; a sparse update of a root missing from the base and of a newer image; a
write batch that straddles the position; a stale master's checkpoint refused; a save
that follows one still open on the server; a master that takes the store while a move
commits; a partition left pending detach; a commit into a new partition while another
session holds a lock on the journal; a layout change during a checkpoint (the position
stores the layout version and the schema fingerprint); a damaged image; a close that
finds a checkpoint running, one whose save fails, and one with nothing to save; a key
saved under two root IDs within one run of the load; images smaller and larger than a
read buffer side by side.

## Sources

ARIES (Mohan et al., TODS 1992); SQL Server In-Memory OLTP durability and recovery
(Microsoft documentation); Tarantool recovery, snapshot and `memtx_sort_threads`
(BSD-2-Clause); FASTER/Garnet recovery and Tsavorite state machine (MIT); Redis
persistence and `rdb.c` `RESIZEDB` (BSD-3-Clause through 7.2); VoltDB command logging;
SingleStore logs and snapshots; PostgreSQL documentation on TOAST, HOT, COPY,
partitioning, `ALTER TABLE … DETACH PARTITION CONCURRENTLY`, `nbtsort.c`, the shutdown
checkpoint and `checkpoint_completion_target` (`checkpointer.c`)
(PostgreSQL Licence). No code is ported.
