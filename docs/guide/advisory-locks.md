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
await departments.ReplaceAsync(department, cancellationToken);
```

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
await RecalculateAsync(42L, work.Token);
```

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
- A held lock has no lease: you may hold it as long as you need, and there is
  nothing to renew. Cancelling the acquisition token after success
  leaves the lock held. Always dispose the handle. Closing or faulting the
  master or detecting a lost connection signals `LockLostToken`. Stop
  protected work when signalled. Cancellation cannot undo an operation
  already sent.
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
On disconnect, open a new child, acquire again and reread the data.
The old handle cannot protect work on the new child. A disconnected
holder may still be running, so guard external effects separately.

## When the holder dies or freezes

Suppose a child holds `department:42` and its machine loses power. The master
is not told. It waits for a sign of life from the child for its
`PeerSilenceTimeout`, 30 seconds by default, then ends the connection of the
child. The lock goes to the next caller once every write that the master had
accepted from that child has published or can no longer publish.

A child that is only frozen for that long, in a debugger or a suspended
virtual machine, loses its locks in the same way. When it runs again,
`LockLostToken` is signalled, but by then another caller may hold the lock, and
your code may run for a moment before it sees the signal. Pass the token to
your protected work, as above. Acquire the lock again on a new child and reread
the data before you go on.

A caller that waits for the lock of a dead child has a limit of its own.
`LockAcquisitionTimeout` is 30 seconds by default too, so a caller that was
already waiting when the machine died can give up just before the lock is
handed on. If your callers should outlast a dead child, do one of these:

- Set `PeerSilenceTimeout` on the master well below the time your callers wait,
  for example to 10 seconds. A healthy child that pauses for longer then loses
  its locks and its connection as well.
- Let the callers wait longer: raise `LockAcquisitionTimeout` where they run, or
  pass a longer timeout for one request. They then also wait longer for a
  holder that is alive.

If you change neither, treat the error `LockAcquisitionTimeout` as "try again
later". The [replication guide](replication.md#when-the-other-end-goes-quiet)
says how to choose `PeerSilenceTimeout`.

## Names

Names are scoped to a database. Use well-formed Unicode with at least one
non-whitespace character. The limit is 65,512 bytes in UTF-8. For example,
an ASCII letter takes one byte and `🙂` takes four. An oversized name raises
`ArgumentException` before the call can queue. Case, spaces and Unicode spelling matter.
`department:42` and `Department:42` are independent. A colon has no special
meaning. Use the same rule for constructing names across all callers.
