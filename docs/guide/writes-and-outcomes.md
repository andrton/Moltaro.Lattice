# Writes and their outcomes

One master executes every write. A write called on a child is sent to the master, executed
there, and its result returned to you. The examples use the `User` and `Setting` types of the
[README](../../README.md#schema).

## One write, one entity

A single write is atomic for one entity. Separate calls are never atomic together. To make a
write depend on what you read, pass the revision from `TryGet`: if the entity changed in
between, the write fails with `RevisionConflict` and changes nothing.

A successful write returns a `LatticeWriteResult`: its operation ID, its position and
whether it changed any data. `Changed` can be false on success.

## Several entities together

Use a batch to add a user and change a setting together, or neither.

```csharp
using var batch = database.CreateWriteBatch();
batch.Insert(new User { Id = 7, Name = "Ada" });
if (settings.TryGet("ui.theme", out var setting, out var revision))
{
    setting["Value"] = "light";
    batch.Replace(setting, revision);
    var result = await batch.CommitAsync();
}
```

- A batch accepts one operation per entity and may span entity types of one database. The
  master executes the whole batch at one position or refuses it as a whole. If the setting
  changed since you read it, `RevisionConflict` means neither change was made.
- No reader sees a change before its node reaches that position. A read that starts after
  that, such as a read with the session of the commit, sees all the changes. A search or
  enumeration that spans the publication may see some entities before it and others after.
- A batch cannot read, and once submitted or disposed it cannot be reused. `Count` tells you
  how many operations you added, not whether they ran.
- Building a batch reserves local memory for its copies. If an addition cannot fit, it
  throws `WriteRejected` with `Limit` set to `Memory`; earlier operations stay in the batch
  and you can retry the addition later. `CommitAsync` checks capacity for execution
  separately.

**We recommend `using`.** Disposing an unsubmitted batch releases its reserved space at once.
An abandoned batch can hold that space until garbage collection. Disposal never submits or
cancels a write: always await `CommitAsync` and check its outcome.

See the [batch sample](../../src/Moltaro.Lattice.Samples/Writes/WriteBatchSample.cs).

## Editing part of an entity

Create an update for an existing key, add commands in execution order and commit it once.
Both kinds of set take schema field names.

```csharp
var edit = database.Set<User>().CreateUpdate(1L);
LatticeCommandResult renamed = edit.Assign("Name", "Ada Lovelace");
edit.Assign<string?>("Department", null);
await edit.CommitAsync();
Console.WriteLine(renamed.Changed);
```

- Each command copies its operands when it is added.
- You can add the update to a batch with `batch.Update(edit)` instead. A successful addition
  consumes the update even if you abandon the batch; an addition refused for memory can be
  retried with the same update.
- A command's `Changed` is available only after a successful commit (on a child, after local
  application) and stays available after the batch is disposed.
- An assignment counts as a change even when the value compares equal. Removing an absent Map
  key or Set member, or adding an existing Set member, leaves the revision as it was when the
  update has no other change. A successful no-op still has a position.

See the [partial update sample](../../src/Moltaro.Lattice.Samples/Writes/PartialUpdateSample.cs).

## When the reply is lost

Suppose you delete a user and lose the reply. The key may have been absent at the time. If
someone has since created a user with that key, a second ordinary delete would remove the
new user. Lattice never retries for you. Instead, every write gets an `OperationId`, with or
without a session; one batch has one ID. Keep it from the write result, or from the
exception if the reply was lost.

When a write through a child fails, check `CommittedPosition` on the exception first. If it
is present, the master has already committed the write: keep that position for your next
read.

| Outcome | What to do |
| --- | --- |
| Success | Use the returned position. `Changed` can be false. |
| `WriteRejected` | Check `Limit` and address the resource shortage. A failed addition leaves earlier batch members intact. |
| `Unavailable` | This attempt could not execute. Read `State` and act as [below](#when-a-write-is-unavailable). An earlier attempt with the same ID may still have run. |
| `IndeterminateOutcome` | Look up the `OperationId` on the master or a connected child. Keep the original request for a possible repeat. |
| `SynchronizationTimeout` with `CommittedPosition` | The master committed. Do not repeat the write. Wait for that position on a node of the same history before reading. |
| `OperationConflict` | The repeat differs from the original request. Check the inputs kept for this ID. |
| `OperationExpired` or `HistoryMismatch` on repeat | The ID cannot be used here. Reconcile what happened before deciding on a new write. |

### When a write is `Unavailable`

Suppose PostgreSQL rolls back a commit, or a child's write waits in its queue past its
deadline. The write did not run, and Lattice does not send it again. What you do next
depends on the instance, so read `database.State`:

- **`Faulted`.** The instance has stopped and does not recover. Close it and open a new
  one. An application that takes the database from dependency injection cannot replace
  that singleton, so it restarts. A durable master reopens the same store: once the cause
  is fixed and the store is open again, send the write again with its operation ID, as
  for `Ready`, within `OperationRetention` ([how long outcomes are
  kept](#how-long-outcomes-are-kept)). A MemoryOnly instance that faulted has lost its
  data.
- **`Ready`.** Send the same request again with its operation ID, as
  [repeating the original request](#repeating-the-original-request) shows. If an earlier
  attempt with that ID did run, the repeat returns its outcome instead of running it
  twice. On a child, check `GetLocalStatus().Connection` first: a `Disconnected` child
  does not reconnect by itself, so open a new child and repeat through it
  ([master and children](replication.md#when-a-child-falls-behind-or-disconnects)).
- **`Closed`.** The instance was closed while the write waited. Repeat on an open instance.
- **Any other state.** The instance is not open yet. Call `OpenAsync`, or await the call
  already made, then repeat.

### Looking up a write

Call `await database.GetOperationStatusAsync(id)`. A connected child asks the master. A lookup
never advances a session and does not prove that a child has applied the write.

| State | Meaning |
| --- | --- |
| `Committed` | `Result` holds the original write result, and `CommandChanges` each update command's outcome in order, even across a batch. For a dependent read, advance your session to the result's position. |
| `Rejected` | `Error` gives the original refusal, with `OperationIndex` and `IndexName` when they apply. A repeat will not check the condition again. |
| `Pending` | A MemoryOnly master admitted the write. It may still be running or need an explicit repeat to finish. A durable master answers `Unknown` until the write commits. |
| `Unknown` | No answer is available, for example on a disconnected child or after a lost status reply. The write may have committed. Ask again on a connected node. |
| `Expired` | The ID can no longer resolve the outcome. Check your application's state before a new write. |

### Repeating the original request

For a pending or unknown outcome, resubmit with the same ID and exactly the same inputs:

```csharp
const long key = 42;
var original = await database.Set<User>().DeleteAsync(key);
var session = new LatticeSession();
await database.Set<User>().InsertAsync(new User { Id = key, Name = "Ada" }, session);

var retry = LatticeSession.ForRetry(original.OperationId, session);
var repeated = await database.Set("User").DeleteAsync(key, retry);
Console.WriteLine(repeated.Changed); // False. The first delete found no user.
```

The repeat returns the original outcome at the original position; Ada is still there. Every write that
uses `retry` reuses the same ID, so use the original session for new work. Keep the spelling,
numeric types, revision conditions and command order of the original, and rebuild a submitted
update or batch from its original inputs. Cancelling a repeat cannot stop an earlier attempt.
See the [retry sample](../../src/Moltaro.Lattice.Samples/Replication/OperationRetrySample.cs).

If the calling process might stop before it receives a reply, set `OperationSubmitting` to
save `id.ToString()` outside the process before each write is submitted, and recover it with
`LatticeOperationId.Parse`. The callback runs once per new write, outside engine locks, and
concurrent writes can overlap, so keep a record per request. If it throws, that write fails
before submission. The ID is enough for a lookup; to repeat, save the original inputs too.

### How long outcomes are kept

- `OperationRetention`, 15 minutes from first admission by default, is how long the master
  can answer for an ID. On a durable master it counts from when the master prepares the
  write for PostgreSQL, before the commit, so a slow commit uses part of it: a write prepared
  at 10:00 whose commit returns at 10:04 can be resolved until 10:15, eleven minutes after
  its commit. A write that never committed can be repeated with its ID for the retention,
  counted from up to two minutes before the ID was issued. A repeat does not extend it. When
  a lookup or a repeat reports that the ID expired, check whether the write took effect
  before you submit a fresh one: a fresh write gets a new ID and may apply the change twice.
  A MemoryOnly master keeps outcomes within `MemoryLimit` and loses them when it closes; its
  replacement starts a new history.
  A durable master keeps them in PostgreSQL, and a reopen keeps the original expiry.
- `OperationAdmissionTimeout`, 20 minutes by default, bounds the wait for room to start a
  durable write, for an earlier attempt with the same ID, or for space to keep a single
  delete at a full budget. When it runs out, joining an unresolved write gives
  `IndeterminateOutcome` and a write that could not start gives `Unavailable`.

Both accept one tick to one day.

## Writes through a child

By default a child allows 30 seconds (`SlowPeerTimeout`) from queuing a write until it
confirms the master's answer; a batch shares that time. Cancellation can withdraw a write
only while it waits in the queue.

- If time runs out in the queue, the child removes that write and reports `Unavailable`.
- If the sender already took it, the child disconnects. Check each affected write's outcome:
  even a failed send may have reached the master.
- An answer confirmed in time stands, including an early refusal of a large request.
- A status lookup through a child has the same deadline; when it is missed the answer is
  `Unknown`. Ask again on the master or a connected child.

After a confirmed commit the child waits separately for local application, up to
`SynchronizationTimeout`. If that wait fails, or the child closes, faults or loses its
connection first, the write ends in `SynchronizationTimeout` with its `CommittedPosition`, and
a supplied session still advances to cover the commit. Do not submit the write again.

Increase the child's `SlowPeerTimeout` (at most one day) if large batches routinely need more
time; a stalled write is then detected later.
