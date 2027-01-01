# The application's tables as the source of the data

**Proposed on 1 January 2027, for the owner's approval with the
[new order of the plan](../../work/epic-1/decisions.md#the-new-order-of-1-january-2027).** Nothing of it is built. The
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
   readers, the rows they name.
3. It publishes the result as one write batch.
4. It then deletes those marks.

**Why all marks at once, from one snapshot.** What is published is then a state the database really
had. A reader never sees one half of a transaction.

**Why marks are deleted and not followed by number.** Two transactions can take the numbers 7 and 8
and commit in the order 8, 7. A master that remembers "read up to 8" never looks at 7 again, and
the copy stays wrong. With a queue, a mark counts until it is deleted, whenever it commits.

**Why deletion comes last.** If the master stops between steps 3 and 4, the rows are read once more
and give the same state.

**At the start** the master takes its leadership, reads the marks and all the tables in one
snapshot, builds the indexes, deletes those marks and only then accepts children. A MemoryOnly
master accepts children while it is still empty; here that would show an empty warehouse.

**Large changes.** One mark can name many keys, as a stock document of 200 lines needs. An import that changes most
of a table marks the whole entity type instead.

## What is guaranteed

1. After `WaitForMarkAsync` every read on that node sees the change, or a later state.
2. After a commit the change reaches the memory as long as a master runs or starts again, whatever
   became of the process that committed.
3. The copy is always a state the tables had, never a mixture. Across several reads there is no
   snapshot, as today.
4. The copy can be behind, on any node. What must not rest on old data is calculated in PostgreSQL, or under an
   [advisory lock](../../guide/advisory-locks.md) with a version check in the `UPDATE`.

It is **not** guaranteed that a change made without a mark is ever seen before the master restarts.

## When the master cannot go on

- **PostgreSQL is out of reach.** The master stops after a bounded time, as a durable master does, because it can no
  longer know what changed.
- **A second master opens on the same tables.** It is refused. Without that rule each would delete marks the other has
  not read.
- **A committed row does not fit** the schema, a unique index or the memory. The master stops and names the entity. It
  cannot refuse what is committed, and it must not go on with a copy it knows to be wrong.

## What it changes in accepted decisions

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

| Protection | Result |
| --- | --- |
| Neither lock nor version | A wrong balance without any failure |
| The lock alone | Right without a failure; one lost lock gives a wrong balance |
| The version alone | Never a wrong balance; more calculations are repeated |
| Lock and version | Never a wrong balance, a negative one, a copy that stays old or a caller that waits for ever |

It also found that a refusal from an old memory can be wrong, which is why the guide asks to compare the version first.

**A prototype.** [ApplicationTables](../../../src/Prototypes/ApplicationTables/README.md) does the same on the real engine and
a real PostgreSQL. In short runs of 3 and 4 seconds with two callers, at the moment of a commit the other node was behind in
all 221 cases, and after a grant of the lock in none of 275. With lost locks, ended connections and a replaced master every
balance equalled the sum of its entries. The long runs and the measurements are still to come.

Both check the design, not an implementation.

## Not included

Saving through Lattice into the tables. Following tables without marks, through logical replication. Databases other than
PostgreSQL. Joins: what is read together is loaded as one entity.

## To be measured

The time from a commit until the node that waits sees it. The time a master needs to load 50,000
and 500,000 rows. How many marks a second the master follows while reads go on. No figure is
promised before.
