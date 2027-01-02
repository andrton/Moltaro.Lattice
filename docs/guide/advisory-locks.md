# Named advisory locks

Two requests edit the same department. Both read its budget, add an amount and
save the result. If both read 100, a change of 20 followed by a change of 5
can leave 105. To serialize these edits, take an exclusive lock **before**
reading the budget. Every editor must use the same name.

Callers can use the master or any of its children. The master coordinates
all requests for a name. The database never checks a lock during an ordinary
read or write. A caller that skips the lock can still change the department.

## Update a department

Here `departments` is a typed set on `database` with a `long` key. The caller
supplies the amount to add in `increase`.

```csharp
await using var edit = await database.Locks.AcquireExclusiveAsync(
    "department:42", cancellationToken);

var department = departments.Get(42L)
    ?? throw new InvalidOperationException("Department 42 is missing.");

department.Budget += increase;
await departments.ReplaceAsync(department, edit.LockLostToken);
```

The write takes `LockLostToken`, so it is not sent if the lock has been lost
([why](#skip-work-if-someone-else-is-busy)).

With both editors using the lock, the second reads the first editor's change.
The two increases leave 125. Await the write inside the scope.
Disposal releases the handle even if the body throws. Earlier successful writes
stay visible if a later one fails. Use a [batch](writes-and-outcomes.md) when
several changes must succeed together.

A reader can request `AcquireSharedAsync` on the same name. Readers may enter
together. Once a writer is queued, new readers wait behind it. Each successful
request owns a separate handle across awaits. A second exclusive request from
the same caller waits too. Take several names in a consistent order. There is
no upgrade from shared to exclusive.

## Read on another child

Suppose one child saves the budget and releases its exclusive lock. On
another child, take a shared lock before reading from that same child.

```csharp
await using var read = await database.Locks.AcquireSharedAsync(
    "department:42", cancellationToken);

var budget = departments.Get(42L)?.Budget;
```

The master includes its current position when granting the lock. The
child waits until it has applied changes through that position to its data
and indexes. The first read inside the scope can see the saved budget
without a separate position wait. Several reads still depend on every
writer following the same convention.

## Skip work if someone else is busy

```csharp
await using var handle = await database.Locks.TryAcquireExclusiveAsync(
    "department:42", cancellationToken);

if (handle is null)
{
    return;
}

using var work = CancellationTokenSource.CreateLinkedTokenSource(
    cancellationToken, handle.LockLostToken);

var department = departments.Get(42L)
    ?? throw new InvalidOperationException("Department 42 is missing.");

department.Budget = await CalculateBudgetAsync(42L, work.Token);
await departments.ReplaceAsync(department, handle.LockLostToken);
```

The work takes a token that follows both the caller and the lock. The write takes
`LockLostToken` itself, not the linked one. The difference matters when the connection to
the master is lost: the child [connects again by
itself](replication.md#when-a-child-falls-behind-or-disconnects) and can write again, but the
lock is gone and another caller may be writing under it. A write that was given
`LockLostToken` is never sent once the lock is lost. A linked token learns of the loss a
moment later, and a write given neither token simply runs.

Where a lost update would hurt, let the database check for it too. Declare a
[version](writes-and-outcomes.md#versions) on the entity type: the replace then fails with
`RevisionConflict` if the next holder changed the entity. A partial update takes the revision from
`TryGet` instead: `await update.CommitAsync(revision, handle.LockLostToken)`.

An immediate try returns `null` on contention. To give a competing edit
200 milliseconds to finish, pass `TimeSpan.FromMilliseconds(200)` between the
name and the cancellation token. A timed try returns `null` if still blocked.
The same choices exist for `TryAcquireSharedAsync`. Cancellation raises
`OperationCanceledException`. Database failures remain errors.

## Waiting and loss

- `AcquireSharedAsync` and `AcquireExclusiveAsync` wait up to
  `LatticeDatabaseOptions.LockAcquisitionTimeout` by default (30 seconds).
  Change it if most work on this instance can wait longer, at the cost of
  keeping callers queued longer. For one request use the timeout overload.
  If still blocked, these calls raise `LatticeException` with
  `LockAcquisitionTimeout`. Set a positive default of at most one day.
  A per-call timeout can also be zero to check once.
- A held lock has no lease, and there is nothing to renew. You may hold it as
  long as you need while this node is open and, on a child, stays
  [connected to its master](#when-the-child-that-holds-a-lock-goes-silent).
  Cancelling the acquisition token after success leaves the lock held. Always
  dispose the handle. `LockLostToken` is signalled when the instance you took the
  lock on closes or becomes Faulted, and on a child when the connection to its
  master ends. Stop protected work when signalled.
  Cancellation cannot undo an operation already sent. A child that connects
  again does not get its locks back.
- Stop the old master before you start another one. If you cannot reach it then, close it as
  soon as you can ([when PostgreSQL cannot be
  reached](hosting.md#when-postgresql-cannot-be-reached)). While both run, both can grant the
  same name. A holder on a child of the old master is told when that master closes or becomes
  `Faulted`, usually at once. It can take longer: for a child that reads slowly, up to the
  master's `SlowPeerTimeout` (30 seconds by default) after that, and for one whose connection
  is lost, its own `PeerSilenceTimeout` (20 seconds by default) after the last thing it heard.
  One delay can follow the other. What such a holder writes through the old master once the new
  one has opened never reaches the new one. A write it sent before that may be saved: after
  `IndeterminateOutcome`, do as [after the loss of a lock](#after-the-loss-of-a-lock). Pass
  `LockLostToken` to every protected write: without it, a write can run through the new master
  after the lock is gone. What the holder does outside the database, such as sending an e-mail,
  can happen twice, so make it safe to repeat.
- A retry can stop waiting while the original write can still publish. In
  that case, even an unrelated edit can delay release if it used the same
  connection or was also submitted locally on the master.
  After `SlowPeerTimeout` (30 seconds by default),
  disposal can return and signal loss while incompatible requests still wait
  for settlement. Check the [write outcome](writes-and-outcomes.md) by
  operation ID before repeating uncertain work.

On a child, even a zero-timeout try needs a reply and may have to catch
up. The reply deadline allows the requested contention time plus
`SlowPeerTimeout`. A missing reply gives `Unavailable`. If application of
the grant position takes longer than `SynchronizationTimeout`, the error
is `SynchronizationTimeout`. A new remote request can also fail with
`Unavailable` if either node cannot reserve memory for it. Only confirmed
contention can give `null`.

The child also waits for confirmation when cancelling a request or
releasing a grant. If confirmation takes longer than `SlowPeerTimeout`,
the child retires the connection. Other handles on that connection can
lose ownership too. Disposal preserves an exception from your code.

## When the child that holds a lock goes silent

Suppose a child holds `department:42` and its machine loses power. Nothing tells
the master. Once it has heard nothing from the child for its
`PeerSilenceTimeout`, 30 seconds by default on a master, it ends the connection of the
child. The lock goes to the next caller when every write that the master had
accepted from the child has taken effect or failed for good. That can take
longer while PostgreSQL is unavailable, and as long as it takes
[while PostgreSQL does not confirm](#while-postgresql-does-not-confirm).

A child that still runs can lose its lock in the same way:

- **Its process was frozen,** in a debugger or a suspended virtual machine, or
  blocking calls held every thread of its thread pool for as long. It learns of
  the loss soon after it runs again.
- **It is cut off from the network.** It goes on running, and learns of the loss
  only after its own `PeerSilenceTimeout`, 20 seconds by default. That is
  usually before the next caller gets the lock: the master may have heard from
  the child for the last time 10 seconds before the cut, and then waits
  20 seconds more. It can take longer, up to the child's whole timeout, if the
  network fails in one direction first, if the operating system of the master gives up the
  connection early, or if the master writes a lot right after the cut, stops or
  is replaced. It takes longer still if the child is busy with a large change.

Until the old holder learns of it, two callers can work under one exclusive
lock. The master takes no write over a connection it has ended, and it hands the
lock on only when the earlier ones have settled. The rest is up to your code.
While it holds the lock:

1. Put the writes of one edit into one [batch](writes-and-outcomes.md).
   Otherwise the loss can leave the edit half done.
2. Pass `LockLostToken` to every protected write, and a token linked to it to the
   rest of the work, as the [example above](#skip-work-if-someone-else-is-busy)
   does, and stop when it is signalled. The signal can come late, so make an
   e-mail or a call to another system safe to repeat.
3. Keep the version that each entity had before the write, until you know that the
   write has succeeded. After a loss it can tell you whether the write is there. If
   the entity type declares a [version](writes-and-outcomes.md#versions), your copy
   holds it. Otherwise keep the revision that [`TryGet`](reading.md#owned-copies)
   gives you with the copy.

A caller that waits for the lock of a silent child can give up before the lock
is handed on, because `LockAcquisitionTimeout` is 30 seconds by default too. A
second attempt with the same wait normally gets it. If the first attempt should
already get it, do one of these:

- Let the callers wait longer: raise `LockAcquisitionTimeout` where they run, or
  pass a longer timeout for one request. They then also wait longer for a
  holder that is alive.
- Shorten `PeerSilenceTimeout`, for example to 9 seconds on the master **and**
  6 seconds on its children. On the master alone, a child that is cut off would
  go on for longer under a lock that another caller already holds. A healthy
  child that pauses for more than about 6 seconds can then lose its locks as
  well. See
  [how to choose the value](replication.md#when-the-other-end-goes-quiet).

### After the loss of a lock

You notice the loss when `LockLostToken` is signalled: the work or the write then
usually ends in `OperationCanceledException`, although your caller cancelled
nothing. Then:

1. Take the exclusive lock again before you write anything, and read the data
   again under it, on the same node. The child
   [connects again by itself](replication.md#when-a-child-falls-behind-or-disconnects);
   until then a lock request fails with `Unavailable`. It takes longer when the
   child [has to load the database again](replication.md#when-a-child-loads-again).
   A write without the lock can overwrite the work of the next holder.
2. If a write was in flight,
   [look up its outcome](writes-and-outcomes.md#looking-up-a-write).
   - `Committed`: it was saved. Do not repeat the edit, or the update at the top
     of this page adds the increase twice.
   - `Rejected` or `Pending`: it was not saved, and now that you hold
     the exclusive lock again it no longer will be. Do not send it again, not
     even with its ID, since it carries data you read under the old lock. Read
     the data again and make the edit as a new write.
   - `Unknown` or `Expired`: it may have been saved or not. Do not send it again
     with its ID: it carries data you read under the old lock. Compare the data
     first, as described below. `Expired` means that you asked later than
     `OperationRetention` allows, 15 minutes by default.

   If the lookup fails with `HistoryMismatch`, a `MemoryOnly` master was opened
   again, and the write is gone with its database.

**When the lookup answers `Unknown` or `Expired`,** the answer does not say whether the
write is there, but the data can. You got the lock again only once the write had settled,
so what you read under it contains the write, or the write will never be there. Compare
every entity that it would have changed with what the entity was before, and take the
first case that fits:

- **The write was a batch, and an entity that it would have replaced, updated or deleted
  still has the version you kept:** the batch is not there, because a batch is saved whole
  or not at all. Make the whole edit again as a new write, from the data you have just
  read. (An update that may change nothing, such as removing a Map key that can be absent,
  does not count.)
- **All are as they were:** each still has the version you kept, and one that you
  wanted to insert is still absent. (If another holder may have deleted it since, absence
  proves nothing: go on as in the next case.) The write changed nothing and no longer will.
  Make the edit again as a new write, from the data you have just read.
- **Any is different,** or you kept no version: it can be your write or the work of
  another holder. After `Unknown`, ask again. If you get no other answer, check in the data
  itself whether your change is there before you make the edit again. If the write was only
  a delete, and the entity is gone, you need nothing more.

## While PostgreSQL does not confirm

Suppose an editor holds `department:42` and sends its write, and just then the synchronous standby
of PostgreSQL goes away. The editor gets `IndeterminateOutcome`: the write may be in PostgreSQL, and then
it appears once the standby is back
([when the standby is away](hosting.md#when-the-standby-is-away)). If the next editor got the lock
now, it would read the old budget, and the write would appear while it works. So the master keeps the
name taken until it knows whether PostgreSQL has the write:

- On the master, disposing the handle waits for `SlowPeerTimeout`, 30 seconds by default, and then returns
  and signals `LockLostToken`.
- On a child, the connection usually ends with that error, and every lock of the child is lost with it
  ([when the standby is away](hosting.md#when-the-standby-is-away), under "A write through a child").
- Nobody else gets the lock for as long as the standby is away, also if the holder was a child that has lost
  its connection meanwhile. A request for it ends as for any lock that is taken: with `null` or
  `LockAcquisitionTimeout`.
- A holder that has no such write keeps its lock. But a write in doubt counts for every lock that
  was taken over the same connection, or on the master itself: disposing any of them waits as above.
- On a child, a lock can be lost because of another one. If a holder on the same child disposes its handle
  meanwhile and that takes longer than `SlowPeerTimeout`, the child disconnects and loses every lock it
  holds. The `LockLostToken` of each holder signals it.

You have nothing to release. Once the standby is back or taken out, the master settles the write and hands
the lock on. The new holder then reads the outcome of that write, whatever it is. Before you make the edit
again, dispose your handle and do as [after the loss of a lock](#after-the-loss-of-a-lock).

## Names

Names are scoped to a database. Use well-formed Unicode with at least one
non-whitespace character. The limit is 65,512 bytes in UTF-8. For example,
an ASCII letter takes one byte and `🙂` takes four. An oversized name raises
`ArgumentException` before the call can queue. Case, spaces and Unicode
spelling matter. `department:42` and `Department:42` are independent. A colon
has no special meaning. Use the same rule for constructing names across all
callers.
