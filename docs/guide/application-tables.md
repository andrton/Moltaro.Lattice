# Your own tables in memory

> **Planned, not built yet.** This page describes how it will work, so that you can judge whether it fits
> your application. The names in the code may still change. What is being built, and when, is in the
> [plan](../work/epic-1/README.md).

A company runs a warehouse. Its data is in PostgreSQL tables of its own: products, the quantity of each
product in each place, documents, movements. Two things are true at once:

- **Writing must be exact.** A document and the quantities it changes are saved together or not at all.
- **Reading must be fast.** People, screens and other systems ask all day what is in stock and look for
  products by barcode, by name, by characteristics. That happens far more often than anything changes.

PostgreSQL is right for the first. For the second, every question costs a trip to the database. This page
is about keeping both: you go on writing to your tables as you do today, and every node of your
application reads them from its own memory.

## In short

> Your tables hold the truth. Lattice holds a copy of them in the memory of every node and keeps it up to date.

- You write with your own SQL, in your own transaction, on any node. Lattice takes no part in it.
- In the same transaction you leave a **mark**: which row changed.
- A node is one running copy of your application. One node, the **master**, reads the marked rows again and passes
  them to the others, which the other pages of this guide call children.
- You read from memory: by key, or through an index.

The copy is never saved anywhere. When the master starts, it reads your tables.

## What you write

The code on this page is the planned contract; the locks exist today. `database` is the open Lattice database, `balances` is its
set of stock balances, and `marks` is the object that writes marks.

**A schema for Lattice.** An entity is one object in memory. The schema says which fields it has and by which indexes
you search. It is a [JSON description](schema.md), not a schema of PostgreSQL.

**A reader for each kind of row.** It says how to get the data out of your tables. Only the master calls it: for every row when it
starts, and for the changed rows afterwards. Then `keys` names them, and a key that returns no row leaves the memory.

```csharp
static async IAsyncEnumerable<StockBalance> ReadBalances(
    NpgsqlConnection connection, IReadOnlyList<string>? keys, [EnumeratorCancellation] CancellationToken cancellationToken)
{
    // SELECT id, product_id, place, quantity, version FROM balance
    // WHERE quantity > 0 AND ($1::text[] IS NULL OR id = ANY($1))      -- $1: keys, or null for every row
    // ... and one StockBalance for each row
}
```

Use the connection you are given: it shows all tables as they were at one moment. Let the result depend on your tables only. A condition such
as `valid_to > now()` changes its answer while no row changes, so nobody leaves a mark.

**The master gets the readers when it opens.** The other nodes are opened [as always](replication.md).

```csharp
var source = new LatticePostgreSqlTableSource(dataSource, marksSchema: "stock_marks")
    .AddReader<Product, Guid>(ReadProducts)
    .AddReader<StockBalance, string>(ReadBalances);

await using var database = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
{
    DatabaseName = "stock",
    PersistenceMode = LatticePersistenceModeEnum.ApplicationTables,
    Schema = schema,
    TableSource = source,
    ListenUri = listenUri,
});
```

**A mark beside every change.** It is one more line in the transaction you already have:

```csharp
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
await InsertMovementAsync(transaction, ...);              // your SQL, as today
await UpdateBalanceAsync(transaction, ...);               // your SQL, as today
var mark = await marks.MarkAsync<StockBalance, string>(transaction, "relay/A", cancellationToken);
await transaction.CommitAsync(cancellationToken);

await database.WaitForMarkAsync(mark, cancellationToken: cancellationToken); // this node now shows the new balance
```

The mark holds the key, not the data. If the transaction rolls back, the mark is gone with it. `MarkManyAsync` takes many keys, and
`MarkAllAsync` marks everything of one kind, for an import. `marks` is made once: `new LatticePostgreSqlMarks(schema, "stock_marks")`.

**Lattice does not write your tables.** In this mode its own write methods fail with the error `ReadOnly`: data has one way in, yours.

## Does a commit reach every node?

No, and it is important to know that. At the moment of the commit the change is in PostgreSQL and nowhere else:

1. Your transaction commits. Every node still shows the old balance.
2. The master looks for marks four times a second, and at once when somebody waits. It reads the row and publishes the new balance. This is change number 58
   (other pages call this number the position).
3. The other nodes receive change 58, each at its own moment.

So a node can show the old balance for a short time. For a list on a screen that does not matter. Where it does
matter, you have two tools:

- **You want to see your own change:** wait for its mark, as above. If the next request can reach another node, hand
  the mark on as text and wait there.
- **You want to change a balance:** calculate it in PostgreSQL, or from memory with a lock and a version check. The
  next section shows both.

## Two people take the same goods

**A calculation that saves nothing just reads the memory.** What is available, which batches to take, what to order: it
needs no lock and no version, because a slightly old answer does no harm and is right a moment later. This
section is about the other kind, a calculation whose result you save.

Ten relays lie on a shelf. Node 1 is asked to issue seven, and node 2 is asked to issue five. Only one of
them can succeed. There are two ways to be sure of that.

### Calculate in PostgreSQL

This is how most applications do it already. In the transaction you lock the product, read the quantity from
the table, check it, and write. Node 2 waits for the lock in PostgreSQL, then reads three and refuses.

**Start with this way.** The result never depends on the memory, so nothing about your posting changes except the
mark. The memory serves the reads, which are nearly all of the work.

### Calculate from memory

Take this way when the calculation needs so much data that reading it from PostgreSQL is what makes it slow.
It needs a [lock of Lattice](advisory-locks.md) and a version number in the row:

```csharp
await using var stock = await database.Locks.AcquireExclusiveAsync("stock:relay", cancellationToken);
var balance = balances.Get("relay/A");                     // from memory: 10, version 1

// ... the transaction as above, where the update says
//     UPDATE balance SET quantity = 3, version = 2 WHERE id = 'relay/A' AND version = 1
// If that changed no row, roll back: the movement and the mark go with it. Then start again, in PostgreSQL.

await database.WaitForMarkAsync(mark, cancellationToken: cancellationToken);  // and only then the lock is released
```

**When nothing fails, the lock is enough.**

| Node 1: issue 7 | PostgreSQL | Node 2: issue 5 |
| --- | --- | --- |
| Gets the lock | 10, version 1 | Waits for the lock |
| Reads 10 from memory: enough, 3 remain | 10, version 1 | Waits for the lock |
| Commits 3 | **3, version 2** | Waits for the lock |
| Waits until the 3 is published as change 58, releases the lock | 3, version 2 | Waits for the lock |
| | 3, version 2 | The master gives it the lock and says: first get to change 58 |
| | 3, version 2 | Has change 58 in memory. **Only now it has the lock** |
| | 3, version 2 | Reads 3 from memory: not enough, refuses |

The commit did not bring the 3 to node 2. The lock did: it is handed over together with the number of the last
change, and node 2 does not get it before its memory has that change. If the network is slow, node 2 waits
longer. If it takes too long, it gets an error and no lock.

**When something fails, the version decides.** Suppose node 1 loses the lock in the middle of its work, because its
connection to the master broke, and goes on without noticing:

| Node 1: issue 7 | PostgreSQL | Node 2: issue 5 |
| --- | --- | --- |
| Gets the lock, reads 10, version 1 | 10, version 1 | Waits for the lock |
| Loses the lock and goes on | 10, version 1 | Gets the lock, also reads 10, version 1 |
| Commits 3: the version is still 1 | **3, version 2** | Calculates 10 − 5 = 5 |
| | 3, version 2 | Writes "5, if the version is 1". It is 2, so no row changes. **Rolls everything back** |
| | 3, version 2 | Starts again, now in PostgreSQL: reads 3, not enough, refuses |

So the memory does not have to be perfect, **as long as the version covers everything you calculated from**. An old
number in memory then costs a second calculation and never puts a wrong number into your table. If the calculation
also reads rows that it does not change, keep one version for everything the lock covers, here for the product: every
change to any of its rows raises it, and every posting checks it. Read that version first and the rows after it. The
other way round, a change that arrives between the two reads gives you an old row with the new version, and the
check passes.

**A row that is missing in memory has no version.** With `quantity > 0` in the reader, a place where nothing is left is not in memory. Somebody may have
received five there a moment ago. Do not take the missing row for zero and write: check the version of the product, or calculate in PostgreSQL.

**The second try calculates in PostgreSQL,** the first of the two ways. It raises the version like every change, and marks
every row it read. If the memory is wrong because
somebody forgot a mark, trying again from memory would fail every time.

**Before you refuse, look at the table.** A refusal writes nothing, so no version stops it. Suppose somebody received
five relays, and the process died right after its commit, before the memory was updated. Ten are there, the memory says
five, and the next person would hear "not enough". Compare the version with the table before you say no. It is one
short query, and only for refusals.

## What to keep in memory

**Keep what is true now. Read history from PostgreSQL.**

| In memory | In PostgreSQL only |
| --- | --- |
| Products, their barcodes, codes, characteristics, prices | Movements and ledger entries |
| Quantities by product and place | Posted documents |
| Batches that still have goods | Batches that are used up |
| Warehouses, places, suppliers, units | Logs, old versions, files |

History only grows: after some years it is many gigabytes, and nobody reads most of it again. Memory holds
every row on every node, so each row has to be worth it. Your reader decides what is loaded: with
`WHERE quantity > 0` in both of its queries, a batch leaves the memory when the last piece is gone.

Lattice does not join entities for you. Load together what is read together: a product with its barcodes and
characteristics is one entity, although it is four tables in PostgreSQL. Then mark the product when any of
the four changes.

## Is it right for your application?

Use it when all of these hold:

- The data belongs in your own tables: other code writes it, SQL reports read it, or it must be saved together
  with something else.
- It is read much more often than it is changed.
- What you need now fits into the memory of each node.
- A short delay on other nodes is acceptable for reading.

Good examples are a product catalog, stock, prices, permissions, settings, reference data.

Use something else when:

| Your case | Take |
| --- | --- |
| The data is used only through Lattice, and you need no tables of your own | A [durable database](hosting.md): Lattice saves it in PostgreSQL itself, and one write is enough |
| The data may be lost at a restart | A MemoryOnly database, which saves nothing |
| Many people change the same row all the time, such as one shared counter | PostgreSQL alone. They wait for one another in any case, and the copy adds work |
| You mostly read long histories and sums over them | PostgreSQL, with the right indexes |

## Rules to keep

1. **Every change leaves a mark,** also an import, a migration and a correction by hand. A migration that fills, replaces or swaps a table calls `MarkAllAsync` in its last transaction. A change without a mark stays
   invisible until the master reads the table again, for example when it starts. Keep the writes of a table in one place, and the mark with them.
2. **One transaction, one wait.** When another module calls your code inside its own transaction, your
   code sets the mark and returns. Whoever commits does the waiting: before the commit there is nothing to wait for. Waiting for any one
   mark of a transaction waits for all of them.
3. **What must be unique is unique in PostgreSQL,** and by the same comparison. When Lattice hears of a change, it is already committed and can no
   longer be refused. An index of Lattice that ignores case stops at `AB-1` beside `ab-1`, which an ordinary unique index of PostgreSQL lets in.
4. **A lock works only if everybody takes it.** If you calculate from memory, all changes of that data go through the same
   function, with the same lock name and the same version check. An import or a correction by hand takes the lock and
   raises the version too.

## When something fails

| What happens | What it means for you |
| --- | --- |
| Your process dies before the commit | Nothing was saved. Do it again |
| It dies after the commit | It was saved, the mark with it. The master applies it |
| `CommitAsync` fails, for example because the connection broke | It was saved or it was not. Look for the document in your table before you repeat it |
| `WaitForMarkAsync` says `HistoryMismatch` | PostgreSQL failed over to another server meanwhile, and the change may be lost. Look for the document in your table |
| `WaitForMarkAsync` says `MarkNotCommitted` | The transaction was rolled back, or it is not committed yet. Wait only after `CommitAsync` has returned |
| `WaitForMarkAsync` runs out of time | It was saved, and only the memory is late. **Do not repeat the operation.** Whoever gets the lock next may still see the old balance; the version check protects the table |
| The master cannot reach PostgreSQL | Reads go on with what was read last. If PostgreSQL is down, nobody can save. If only the master is cut off, the others go on saving, and the memory falls behind. On the master `GetLocalStatus()` gives the reason `SourceNotRead`, and `SourceReadAtUtc` says from when its data is. When PostgreSQL is back, the master reads your tables again by itself |
| One of your readers fails, for example because a column was renamed | Saving works, and reads go on, but **no change of any table reaches the memory** until the reader works again. `SourceFailure` in the status names the cause. Watch for `SourceNotRead` and raise an alarm |
| Waits become slow, and `SourceFailure` names a mark | The master could not use a mark, for example because of a typing error in a trigger, and read every table instead. Correct the name or the key |
| A master that lost PostgreSQL goes on, and you open another one | Close the old one first. Until then its nodes show stock that gets older. `SourceReadAtUtc` on each node says from when its data is |
| The master is down | The other nodes go on answering reads with what they have, which may be old. Writing in PostgreSQL works, and the marks wait for the master. No lock of Lattice is given, so nothing that calculates from memory starts |
| The master starts again | It reads your tables first and serves the nodes after that. Each of them then loads the copy again, and for that time [its reads wait or fail](replication.md#when-a-child-loads-again). The linked page has measured times |
| A committed row does not fit the schema or a unique index you declared for Lattice | The master stops and names the row. Close it at once, since the other nodes go on with what they have. It does not go on with a copy it knows to be wrong. Correct the row in your table, then open the master again |

## Why it is built this way

- **Why not pass your transaction to Lattice?** Then Lattice would have to write your tables, through a mapping for
  every one of them, and only the node with the master could write. A mark is one row, and every node can write.
- **Why not copy the data into Lattice yourself after the commit?** The process can die in between. The data is saved then,
  the copy is not, and nobody knows. A mark is saved with the data or not at all.
- **Why a mark in your code and not a trigger?** A trigger cannot be forgotten, but it hides a part of your logic in the
  database, and some teams forbid triggers. If you prefer one, it can insert
  the same row: `INSERT INTO stock_marks.mark (entity, keys) VALUES ('StockBalance', '["relay/A"]')`. The master creates this table when it first opens,
  so open one master before the first program that sets marks: without the table your transaction fails.

How the master follows the marks without losing one is in the
[design](../design/questions/application-tables.md). A [prototype](../../src/Prototypes/ApplicationTables/README.md) tries to
break the stock example by stopping nodes, connections and the master.
