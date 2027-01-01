# The application's tables as the source of the data

**Proposed on 1 January 2027; its place in the plan was approved by the owner on the same day
([the new order](../../work/epic-1/decisions.md#the-new-order-of-1-january-2027)).** Nothing of it is built. The
[guide](../../guide/application-tables.md) explains it to the person who uses it, with the example of a warehouse; this
page holds the mechanism and its reasons. Names in the code are provisional until the contracts of
[S44](../../work/epic-1/sprints/s44.md) and [S45](../../work/epic-1/sprints/s45.md).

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
are not needed now, as long as both of its queries leave out the same ones.

## How a change reaches the memory

1. `MarkAsync` inserts a row and sends a `NOTIFY`. PostgreSQL delivers it only after the commit, so the master
   never hears of a transaction that rolled back. The master also looks by itself at an interval,
   for the case that a notification was lost with its connection.
2. In one `REPEATABLE READ` transaction the master reads all marks it can see and, through the
   readers, the rows they name. A key that returns no row is a deleted entity.
3. It publishes the result as one write batch.
4. It then deletes those marks.

**Why all marks at once, from one snapshot.** What is published in one step is then a state the database really had.

**Why marks are deleted and not followed by number.** Two transactions can take the numbers 7 and 8
and commit in the order 8, 7. A master that remembers "read up to 8" never looks at 7 again, and
the copy stays wrong. With a queue, a mark counts until it is deleted, whenever it commits.

**Why deletion comes last.** If the master stops between steps 3 and 4, the rows are read once more
and give the same state.

**Large changes.** One mark can name many keys, as a stock document of 200 lines needs. An import that changes most
of a table marks the whole entity type instead. The master then reads all of it and also removes what is gone.

## One connection, and what its loss means

The master reads, deletes marks and answers waits on **one connection**, which holds a session advisory lock of
PostgreSQL for these tables. While that connection lives nobody else has the lock, so nobody else deletes marks. A
second master is refused.

When the connection ends, the master takes the lock on a new one and **reads all tables again**, as if every entity type
were marked. Its children stay connected and receive the differences. If another master has the lock, or PostgreSQL stays out of reach
for the recovery time, it stops, as a durable master does. Its own old connection, whose end PostgreSQL may not have noticed
yet, is not another master: it is ended, as a durable master does today.

One rule so covers every gap. Another master may have come, deleted marks and gone. PostgreSQL may have failed over to a
standby that had not received the last commits. In both cases the marks do not tell what was missed, and the tables do.

**At the start** the master does the same and accepts children only afterwards. A MemoryOnly master accepts
children while it is still empty; here that would show an empty warehouse.

## How a wait is answered

`MarkAsync` returns the number of the mark, the ID of its transaction and the timeline of PostgreSQL, which changes with every
failover. A child asks its master, and the master asks PostgreSQL on its one connection. The timeline is compared first. A mark of
another timeline is answered "not known, look in your table", whether a mark with its number is there or not. Then comes the
state of the transaction (`pg_xact_status`) and then, in a statement of its own, the mark:

| The transaction | The mark | The answer |
| --- | --- | --- |
| Of another timeline | | An error: not known, look in your table. The failover may have lost the transaction, and another one may have its ID now |
| Committed | Is there | Once it is applied, the position of the master |
| Committed | Is gone | It was applied: the position of the master |
| Rolled back | | An error: nothing was saved |
| Still running | | An error: wait after the commit, not before it |
| So old that PostgreSQL has forgotten it | Is gone | As for a committed one |

The node then waits for that position, as a child does today. The order of the last two questions matters: asked the other
way round, or from one snapshot, a commit between them looks like a mark that was applied. After a new connection no wait is
answered until the tables read over it are published: another master may have removed the mark of a change that this one
does not have yet. What the function returns is taken from the documentation of PostgreSQL 18 and not yet tried; how the
timeline is read is left to S45.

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

**A committed row that does not fit** the schema, a unique index or the memory stops the master, which names the
entity. It cannot refuse what is committed, and it must not go on with a copy it knows to be wrong.

**A restart of the master** begins a new history, so every child loads the copy again, and its reads wait or fail for that
time, as [today](../../guide/replication.md#when-a-child-loads-again). S44 measures how long that is. If it is too long for an
application that never stops reading, the owner decides what to do about it, with the figure.

## What it changes in accepted decisions

S44 amends these records together with its contract.

- **[Q09.3](../../decisions/external-transactions.md).** Lattice still takes part in no transaction:
  the application owns it, commits it and only adds a row of ours. What falls is the sentence that
  there is no built-in outbox.
- **Principle 4, one master executes writes.** In this mode PostgreSQL decides the writes and the
  master distributes them. In the other modes the principle stands.
- **[Persistence modes](../../decisions/persistence-modes.md).** A third one beside Durable and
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

Neither covers a second master, a row that is read and not changed, or a change without a mark. Both check the design,
not an implementation.

## Not included

Saving through Lattice into the tables. Following tables without marks, through logical replication. Databases other than
PostgreSQL. Joins: what is read together is loaded as one entity.
