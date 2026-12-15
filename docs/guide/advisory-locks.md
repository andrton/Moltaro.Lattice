# Named advisory locks

Two requests edit the same department. Both read its budget, add an amount and
save the result. If both read 100, a change of 20 followed by a change of 5
can leave 105. To serialize these edits, take an exclusive lock **before**
reading the budget. Every editor must use the same name.

**Available on the master.** A child currently refuses lock acquisition with
`NotSupportedException`. A lock on a master cannot stop another caller from
writing without participating in this convention, including through a child.

## Update a department

Here `departments` is a typed set on the master with a `long` key. The caller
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
- A held lock has no lease. Cancelling the acquisition token after success
  leaves the lock held. Always dispose the handle. Closing or faulting the
  master signals `LockLostToken`. Stop protected work when signalled. A
  cancellation cannot undo an operation already sent.
- A retry can stop waiting while the original write can still publish. In
  that case, release can wait for earlier unresolved work on the same master,
  even an unrelated edit. After `SlowPeerTimeout` (30 seconds by default),
  disposal can return and signal loss while incompatible requests still wait
  for settlement. Check the [write outcome](writes-and-outcomes.md) by
  operation ID before repeating uncertain work.

Names are scoped to a database. Use well-formed Unicode with at least one
non-whitespace character. The limit is 65,512 bytes in UTF-8. For example,
an ASCII letter takes one byte and `🙂` takes four. An oversized name raises
`ArgumentException` before the call can queue. Case, spaces and Unicode spelling matter.
`department:42` and `Department:42` are independent. A colon has no special
meaning. Use the same rule for constructing names across all callers.
