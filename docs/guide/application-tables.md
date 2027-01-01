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
- One node, the master, reads the marked rows again and passes them to the other nodes.
- You read from memory: by key, or through an index.

The copy is never saved anywhere. When the master starts, it reads your tables.

## What you write

**A reader for each kind of row.** It says how to get the data out of your tables. Only the master calls it.

```csharp
class StockBalanceSource : ILatticeSource<StockBalance, string>
{
    // The master starts: everything.
    public IAsyncEnumerable<StockBalance> LoadAllAsync(NpgsqlConnection connection, CancellationToken cancellationToken);

    // Something changed: these rows only. A key that returns nothing leaves the memory.
    public IAsyncEnumerable<StockBalance> LoadAsync(
        NpgsqlConnection connection, IReadOnlyList<string> keys, CancellationToken cancellationToken);
}
```

**A mark beside every change.** It is one more line in the transaction you already have:

```csharp
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
await InsertMovementAsync(transaction, ...);              // your SQL, as today
await UpdateBalanceAsync(transaction, ...);               // your SQL, as today
var mark = await changes.MarkAsync<StockBalance>(transaction, "relay/A", cancellationToken);
await transaction.CommitAsync(cancellationToken);

await database.WaitForMarkAsync(mark, cancellationToken); // this node now shows the new balance
```

The mark holds the key, not the data. If the transaction rolls back, the mark is gone with it.

## Does a commit reach every node?

No, and it is important to know that. At the moment of the commit the change is in PostgreSQL and nowhere else:

1. Your transaction commits. Every node still shows the old balance.
2. The master notices the mark, reads the row and publishes the new balance. This is change number 58.
3. The other nodes receive change 58, each at its own moment.

So a node can show the old balance for a short time. For a list on a screen that does not matter. Where it does
matter, you have two tools:

- **You want to see your own change:** wait for its mark, as above.
- **You want to calculate from memory:** take a lock first. The next section says why that is enough.

## Two people take the same goods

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

await database.WaitForMarkAsync(mark, cancellationToken);  // and only then the lock is released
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
| | 3, version 2 | Writes "5, if the version is 1". It is 2. **Nothing is written** |
| | 3, version 2 | Calculates again, sees 3, refuses |

So the memory does not have to be perfect. An old number in memory costs a repeated calculation. It cannot put a wrong
number into your table.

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
| The data may be lost at a restart | A MemoryOnly database |
| Many people change the same row all the time, such as one shared counter | PostgreSQL alone. They wait for one another in any case, and the copy adds work |
| You mostly read long histories and sums over them | PostgreSQL, with the right indexes |

## Rules to keep

1. **Every change leaves a mark,** also an import, a migration and a correction by hand. A change without a mark stays
   invisible until the master starts again. Keep the writes of a table in one place, and the mark with them.
2. **One transaction, one decision to wait.** When another module calls your code inside its own transaction, your
   code sets the mark and returns. Whoever commits does the waiting: before the commit there is nothing to wait for.
3. **What must be unique is unique in PostgreSQL.** When Lattice hears of a change, it is already committed and can no
   longer be refused.
4. **A lock works only if everybody takes it.** If you calculate from memory, all changes of that data go through the same
   function, with the same lock name and the same version check.

## When something fails

| What happens | What it means for you |
| --- | --- |
| Your process dies before the commit | Nothing was saved. Do it again |
| It dies after the commit | It was saved, the mark with it. The master applies it |
| `WaitForMarkAsync` runs out of time | It was saved, and only the memory is late. **Do not repeat the operation** |
| The master is down | Nodes go on answering reads with what they have. Writing in PostgreSQL works, and the marks wait for the master. No lock of Lattice is given, so nothing that calculates from memory starts |
| The master starts again | It reads your tables first and serves the nodes after that |
| A committed row does not fit the schema of Lattice | The master stops and names the row. It does not go on with a copy it knows to be wrong |

## Why it is built this way

- **Why not pass your transaction to Lattice?** Then Lattice would have to write your tables, through a mapping for
  every one of them, and only the node with the master could write. A mark is one row, and every node can write.
- **Why not copy the data into Lattice yourself after the commit?** The process can die in between. The data is saved then,
  the copy is not, and nobody knows. A mark is saved with the data or not at all.
- **Why a mark in your code and not a trigger?** A trigger cannot be forgotten, but it hides a part of your logic in the
  database, and some teams forbid triggers. If you prefer one, it can insert the same row.

How the master follows the marks without losing one is in the
[design](../design/questions/application-tables.md). A [prototype](../../src/Prototypes/ApplicationTables/README.md) tries to
break the stock example by stopping nodes, connections and the master.
