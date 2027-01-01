# The application's tables as the source of the data

**Proposed on 1 January 2027; its place in the plan was approved by the owner on the same day
([the new order](../../work/epic-1/decisions.md#the-new-order-of-1-january-2027)).** Nothing of it is built. The
[guide](../../guide/application-tables.md) explains it to the person who uses it, with the example of a warehouse; this
page holds the mechanism and its reasons. Names and signatures are in the contracts of [S44](../../work/epic-1/sprints/s44.md#the-contract) and [S45](../../work/epic-1/sprints/s45.md#the-contract).

## The need

An application saves a document and the balances it changes in one transaction of its own PostgreSQL tables,
and reads the balances all day on every node. Data in Lattice is fast to read on every node but takes no part
in such a transaction ([Q09.3](../../decisions/external-transactions.md)). Data in the tables commits together,
but each read goes to PostgreSQL.

## The proposal

> The application's tables hold the truth. Lattice holds a copy of them in the memory of every
> node, with indexes, and keeps it up to date.

- The application writes its tables with its own SQL, in its own transaction, on any node.
- In the same transaction it leaves a **change mark**: the entity type and the keys that changed. The owner chose
  a mark set in code over a trigger.
- The master reads the marked rows again through the application's readers and publishes them. Children follow
  as they do today.
- The copy is never saved. A master that starts loads the tables.

It is a mode of the whole instance, chosen at open. In this mode Lattice refuses its own writes:
data has one way in. An application that also wants Lattice to store data opens a second instance.

An entity is what its reader returns. So one entity can come from several tables, and a reader can leave out rows that
are not needed now. What it returns may depend only on the tables: a condition on the time of day changes without a mark.

## How a change reaches the memory

The master **looks** at the tables: when it opens, at an interval, and at once when somebody waits for a change. A look has these steps:

1. It begins a `REPEATABLE READ` transaction and reads all marks its snapshot shows.
2. Through the readers, in the same transaction, it reads the rows the marks name. A key that returns no row is a deleted entity.
3. It checks that no table it read was rewritten since the snapshot. If one was, it throws the look away and begins again.
4. It compares the rows with the memory and publishes what differs as one write batch.
5. It deletes the marks it read, by their numbers.

**Why all marks at once, from one snapshot.** What is published in one step is then a state the database really had.

**Why marks are deleted and not followed by number.** Two transactions can take the numbers 7 and 8
and commit in the order 8, 7. A master that remembers "read up to 8" never looks at 7 again, and
the copy stays wrong. With a queue, a mark counts until it is deleted, whenever it commits.

**Why deletion comes last.** If the master stops between steps 4 and 5, the rows are read once more
and give the same state.

**Why step 3.** After a `TRUNCATE`, or an `ALTER TABLE` that rewrites the table, a transaction with an older snapshot sees the table
[empty](https://www.postgresql.org/docs/18/mvcc-caveats.html). Without the check a migration during a look would empty the warehouse, and
no mark would repair it. For every table and materialized view the session has locked, `pg_class.relfilenode` of the snapshot is compared
with `pg_relation_filenode`; a locked one that is not in the snapshot counts as changed too.

**Why step 4 compares.** A mark for a whole entity type, and every new connection, read whole tables. An upsert sends an
entity to every child although nothing in it changed, so 50,000 products would travel for one that differs. The comparison also finds what is
gone: whatever the reader did not return. It may take an equal entity for a different one, which costs traffic, and never the reverse.

**Large changes.** One mark can name many keys, as a stock document of 200 lines needs. An import that changes most
of a table marks the whole entity type instead.

**Why no `NOTIFY`.** It would tell the master of a commit at once. But PostgreSQL then commits one such transaction after another on the
whole server, refuses to prepare it for a two-phase commit, and fails the commit when its queue is full. A mark must not do that to the
application. Whoever waits makes the master look at once; whoever does not wait sees the change one interval later.

## One connection, and what its loss means

The master does all of this on **one connection**, which holds a session advisory lock of PostgreSQL for these marks. While that
connection lives nobody else has the lock, so nobody else deletes marks. A second master is refused.
Every look checks that its own session holds the lock: behind a pooler that shares connections between transactions it does not.

When the connection ends, the master takes the lock on a new one and **reads all tables again**, as if every entity type
were marked. Its children stay connected and receive the differences. Its own old connection, whose end PostgreSQL may not have noticed
yet, is not another master: it is ended, as a durable master does today.

One rule so covers every gap. Another master may have come, deleted marks and gone. PostgreSQL may have failed over to a
standby that had not received the last commits. In both cases the marks do not tell what was missed, and the tables do.

**At the start** the master does the same and accepts children only afterwards. A MemoryOnly master accepts
children while it is still empty; here that would show an empty warehouse.

## When the master cannot read, and when it stops

**It cannot read:** PostgreSQL is out of reach, or a reader fails. The master goes on answering reads with the last state it read, says so in
its status together with the time of that state, and tries again at every interval. A durable master stops in this case, because writes wait for it. Here none do.
Nobody can save while PostgreSQL is down, so the copy is then not even behind. A master that is cut off alone does fall behind, and
only its status tells. *This is the recommendation; the approved acceptance of S44 says "stops". The owner decides.*

**It stops,** and says why, in two cases:

- Another master has the lock.
- A committed row does not fit the schema, a unique index or the memory. It cannot refuse what is committed, and it must not go
  on with a copy it knows to be wrong. Before it stops it reads everything once more: barcode X that moved from product A to product B,
  with a mark for B alone, does not fit beside the old A, and the tables are right.

## How a wait is answered

What a caller waits for is the **transaction**, not one of its marks. `MarkAsync` returns the ID of the transaction, with the identity of the
server and its timeline, which changes with every failover. All marks of one transaction return the same. A child asks its master.

The master looks at once, or joins the next look if one is running. Many waits share a look. In the snapshot of that look it asks for
each transaction whether it was complete (`pg_visible_in_snapshot`) and how it ended (`pg_xact_status`):

| The transaction | The answer |
| --- | --- |
| Of another server or timeline, or with an ID this server has not given yet | An error: not known, look in your table. The failover may have lost it, and another one may have its ID now |
| Complete in the snapshot and committed | Once the look is published, the position of the master |
| Complete, and so old that PostgreSQL has forgotten how it ended | The same: whatever it committed is in memory |
| Rolled back | An error: nothing was saved |
| Not complete in the snapshot | An error: wait after the commit, not before it |

The node then waits for that position, as a child does today. A snapshot that shows the transaction as complete shows all its marks
that were not applied before, so nothing depends on finding a mark or on the order of two questions. A wait during a load, or after a
new connection, is answered by the look that reads the tables.

**What a wait does not tell** is whether a commit succeeded that reported an error. If the server crashed before the commit reached
its disk, it can give the same ID to another transaction. So a caller waits only after `CommitAsync` returned.

## What is guaranteed

1. After `WaitForMarkAsync` every read on that node sees the change, or a later state.
2. After a commit the change reaches the memory as long as a master runs or starts again, whatever
   became of the process that committed.
3. What the master publishes is always a state the tables had. Across several reads there is no snapshot, as today.
4. The copy can be behind, on any node. What must not rest on old data is calculated in PostgreSQL, or under an
   [advisory lock](../../guide/advisory-locks.md) with a version check in the `UPDATE`. The version covers every row the
   calculation read, also those it does not change: an old row that is only read fails no check. It is
   read before those rows, because several reads are no snapshot. A posting that is refused by
   the version calculates again in PostgreSQL and marks the rows, so that a forgotten mark cannot refuse it for ever.

It is **not** guaranteed that a change made without a mark is seen before the master reads its table again.

**A text primary key is compared exactly** in this mode. With a key that ignores case the mark `relay/a` finds no row `Relay/A` in PostgreSQL,
and the master would remove the entity. Such a schema is refused at the open.

**A restart of the master** begins a new history, so every child loads the copy again, and its reads wait or fail for that
time, as [today](../../guide/replication.md#when-a-child-loads-again). S44 measures how long that is. If it is too long for an
application that never stops reading, the owner decides what to do about it, with the figure.

## What it changes in accepted decisions

S44 amends these records together with its contract.

- **[Q09.3](../../decisions/external-transactions.md#the-applications-own-tables-as-the-source).** Lattice still takes part in no transaction:
  the application owns it, commits it and only adds a row of ours. What falls is the sentence that
  there is no built-in outbox.
- **Principle 4, one master executes writes.** In this mode PostgreSQL decides the writes and the
  master distributes them. In the other modes the principle stands.
- **[Persistence modes](../../decisions/persistence-modes.md#a-third-mode-the-applications-tables).** A third one beside Durable and
  MemoryOnly.
- **The [provider contract](../../decisions/persistence-backends.md)** stays as it is. It stores
  opaque bytes, so a reader of tables cannot be one of its providers.

## What was checked

**A model.** On 1 January 2027 a small model of the stock example was searched through every order of events, with two
nodes that calculate from memory and up to two failures: a lost lock, a node that dies, a master that restarts.
Without lock and version a balance is wrong without any failure. With the lock alone one lost lock is enough. With the
version, with or without the lock, none is ever wrong. A refusal from an old memory can be wrong, which is why the guide asks to
look at the table first.

**A prototype.** [ApplicationTables](../../../src/Prototypes/ApplicationTables/README.md#results-of-1-january-2027) does the same on the real
engine and a real PostgreSQL. In a minute with 198 ended connections and 24 replaced masters, 35,460 movements were saved and every
balance equalled the sum of its entries. Without the version check 15 of 16 balances were wrong.

**The study of S44** held the mechanism against Debezium, the logical replication of PostgreSQL, Hazelcast, Ignite and the change tracking of SQL
Server, which also hands out keys and has the current rows read in one snapshot. It corrected steps 3 and 4, the wait and the `NOTIFY`.

**On PostgreSQL 18.7 and 14.25,** with an ordinary role: a table of 5 rows showed 0 to an older snapshot after a change of a column's type, a
`TRUNCATE`, also of a partition, and a replacement by a new table of the same name. The check of step 3 found each of them. The answers of
`pg_visible_in_snapshot` and `pg_xact_status` are as the table above says, for a prepared transaction and inside a savepoint too.

Neither the model nor the prototype covers a second master, a row that is read and not changed, or a change without a mark. All of this checks the design,
not an implementation.

## Not included

Saving through Lattice into the tables. Following tables without marks, through logical replication. Databases other than
PostgreSQL. Joins: what is read together is loaded as one entity.
