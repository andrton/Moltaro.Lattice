# Writes and their outcomes

One master executes every write. A write called on a child is sent to the master, executed
there, and its result returned to you. The examples use the `User` and `Setting` types of the
[README](../../README.md#schema).

## One write, one entity

A single write is atomic for one entity. Separate calls are never atomic together. To make a
write depend on what you read, give the entity type a [version](#versions) and replace or
delete the copy you read, or pass the revision from `TryGet` to a partial update: if the
entity changed in between, the write fails with `RevisionConflict` and changes nothing.

A successful write returns a `LatticeWriteResult`: its operation ID, which names this write if
you need to look it up or repeat it; its position, the point in the database history where it
took effect, which a later read can [wait for](reading.md#reading-your-own-writes); and whether
it changed any data. `Changed` can be false on success.

## Several entities together

Use a batch to add a user and change a setting together, or neither.

```csharp
using var batch = database.CreateWriteBatch();
batch.Insert(new User { Id = 7, Name = "Ada" });
if (settings.TryGet("ui.theme", out _, out var revision))
{
    var theme = settings.CreateUpdate("ui.theme");
    theme.Assign("Value", "light");
    batch.Update(theme, revision);
    var result = await batch.CommitAsync();
}
```

- A batch accepts one operation per entity and may span entity types of one database. The
  master executes the whole batch at one position or refuses it as a whole. If the setting
  changed since you read it, `RevisionConflict` means neither change was made.
- No reader sees a change before its node reaches that position. A read that starts after
  that, such as a read after `WaitForPositionAsync` for the position of the commit, sees all
  the changes. A search or enumeration that spans the publication may see some entities
  before it and others after.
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

## Versions

Suppose two people edit the same user in a form. Each reads the user, changes a field and
saves the whole object. Without a check, the second save quietly undoes the first. A version
on the entity type prevents that: every read fills it, and saving a copy that is no longer
current fails. Declare it in the schema, as the [schema guide](schema.md#versions) shows.
Here `User` has a `String` version in its property `ConcurrencyStamp`:

```csharp
var users = database.Set<User>();
var ada = users.Get(1L)!;                  // ConcurrencyStamp holds the version read
ada.Name = "Ada Lovelace";
await users.ReplaceAsync(ada);             // RevisionConflict if Ada changed since the read
Console.WriteLine(ada.ConcurrencyStamp);   // the new version, written back
```

When the save fails with `RevisionConflict`, read the entity again, show the current values or
merge the change into them, and save the new copy.

- **The database owns the value.** An insert and an upsert ignore the version they are
  given. A partial update that assigns it is an `ArgumentException`.
- **Replace checks it.** The master compares the version as it executes the replace, so no
  other write comes between the check and the change. A stale version, an unset one (0,
  `null` or empty), a value the database did not assign, or a missing entity fails with
  `RevisionConflict` and changes nothing; in a batch the whole batch is refused.
- **Delete given the entity checks it too.** `DeleteAsync(entity)` and `batch.Delete(entity)`
  check the version as a replace does. A delete by key checks nothing, and an absent key is an
  ordinary result. On a type without a version, a delete given the entity deletes by its key,
  unconditionally.
- **Upsert checks nothing.** Use it when the last save should win.
- **Write-back.** After a successful insert, replace or upsert, through a class or by name,
  the object you passed holds the new version, so you can save it again without reading it.
  In a batch this holds for each such member once `CommitAsync` succeeds. A failure leaves
  the object unchanged, and a delete never touches it. Do not change the object until the
  call completes.
- **A partial update checks a revision, not the version.** Pass the revision `TryGet`
  returns to `CommitAsync`. A `String` version gives it back too:
  `await edit.CommitAsync(LatticeRevision.Parse(ada.ConcurrencyStamp!))`.

The two forms differ in what they can promise. A `String` version is the text of the whole
revision, 32 characters: `LatticeRevision.Parse` gives the revision back. Choose it unless you
want a number. An `Int64` version creates no string, but it keeps 64 of the revision's 128 bits:

- It does not convert back to a revision: a partial update takes its revision from `TryGet`.
- It is never 0. Two states that one master wrote between its open and its close have different
  values, unless a batch has 65,536 members or more. With such a batch, or with a restart
  between the two states, they are equal by a chance of about 1 in 2^60. A stale copy would be
  saved only if they are equal. For ordinary use that is no reason to avoid this form.
- Do not use it to tell entities apart.

This holds for the first 2^48 writes and batches of a store, about nine years at a million a
second. Beyond that nothing is refused, but the promises end: choose `String` for such a store.

The check also holds when PostgreSQL fails over to a standby that had not received the last
writes. A copy read from a lost write no longer matches the entity in the store, so saving it
fails with `RevisionConflict`, even if nobody has changed the entity since: read it again. If the
new master wrote the entity at the very position of the lost write, the two versions are equal by
a chance of 1 in 2^32, in either form.
[Hosting](hosting.md#keeping-data-in-postgresql) says how to keep a failover from losing writes.

See the [versions sample](../../src/Moltaro.Lattice.Samples/Writes/VersionSample.cs).

## When the reply is lost

Suppose you delete a user and lose the reply. The key may have been absent at the time. If
someone has since created a user with that key, a second ordinary delete would remove the
new user. Lattice never retries for you. Instead, every write gets an `OperationId` before it
can execute; one batch has one ID. Keep it from the write result, or from the exception if the
reply was lost. An exception without an `OperationId` means the write never got one and never
executed: submit it again as a new write.

When a write through a child fails, check `CommittedPosition` on the exception first. If it
is present, the master has already committed the write: keep that position, and wait for it
before your next read.

| Outcome | What to do |
| --- | --- |
| Success | Keep the returned position for a dependent read. `Changed` can be false. |
| `WriteRejected` | Check `Limit` and address the resource shortage. A failed addition leaves earlier batch members intact. |
| `Unavailable` | This attempt could not execute. Read `State` and act as [below](#when-a-write-is-unavailable). An earlier attempt with the same ID may still have run. |
| `IndeterminateOutcome` | Look up the `OperationId` on the master or a connected child. A `Faulted` master refuses that: [open the store again](hosting.md#when-postgresql-cannot-be-reached) first. Keep the original request for a possible repeat. |
| `SynchronizationTimeout` with `CommittedPosition` | The master committed. Do not repeat the write. Wait for that position on a node of the same history before reading. |
| `OperationConflict` | The repeat differs from the original request. Check the inputs kept for this ID. |
| `OperationExpired` or `HistoryMismatch` on repeat | The ID cannot be used here. Reconcile what happened before deciding on a new write. |
| `OperationExpired` on a new write | The write reached the master after the window of its new ID, as a write through a child can, also after a [long absence of the standby](hosting.md#when-the-standby-is-away), and did not run unless the ID was repeated elsewhere. Submit it again as a new write, after a short pause: the child may need a moment before its new IDs are accepted. If this recurs, widen `OperationRetention` ([writes through a child](#writes-through-a-child)). |
| `HistoryMismatch` on a new write | While the call was under way, the child loaded another database, for example because a `MemoryOnly` master was opened again. The write did not run. Read what the database holds now, and submit it as a new write if you still want it. |

### When a write is `Unavailable`

Suppose PostgreSQL rolls back a commit, or a child's write waits in its queue past its
deadline. The write did not run, and Lattice does not send it again.

If you made the write under an advisory lock, first make sure that you still hold it. If you lost
it, do not send the write again, neither as a new write nor with its ID: do as
[after the loss of a lock](advisory-locks.md#after-the-loss-of-a-lock).

Otherwise send it again yourself:

- **A first call**, one without `repeatOf`, goes again as a new write. It never executed, whether
  its exception has an `OperationId` or not. One exception: if your application has already
  repeated its ID elsewhere, for example from an ID that `OperationSubmitting` saved, that repeat
  may have run. Then send it with the same ID, not as a new write.
- **A call that was itself a repeat** goes again with the same ID, as
  [repeating the original request](#repeating-the-original-request) shows, and within
  `OperationRetention` ([how long outcomes are kept](#how-long-outcomes-are-kept)). An earlier
  attempt with that ID may have run. The repeat then returns its outcome instead of running it
  twice.

When you can send it depends on the instance, so read `database.State`:

- **`Faulted`.** The instance has stopped and does not recover. Close it and open a new
  one, or only close it if [another master has replaced it](hosting.md#when-postgresql-cannot-be-reached).
  An application that takes the database from dependency injection cannot replace
  that singleton, so it restarts. A durable master reopens the same store: send the write once
  the cause is fixed and the store is open again. A MemoryOnly instance that faulted has lost
  its data.
- **`Ready`.** On a durable master, check `GetLocalStatus()` first: with the `Reason`
  `StoreNotConfirming`, PostgreSQL confirms no write at the moment, so send it once that reason is
  gone ([when the standby is away](hosting.md#when-the-standby-is-away)). On a child, check
  `GetLocalStatus()` first: a `Disconnected` child connects again by itself, so send it once it
  is `Connected`. With the `Reason` `MasterRefused` or `SchemaChanged` it does not come back
  without you ([master and children](replication.md#when-the-master-refuses-the-child)).
  A child does not show that PostgreSQL does not confirm. If writes through a connected child keep
  failing, look at the reason on the master, and wait until it is gone before you send them again.
- **`Closed`.** The instance was closed while the write waited. Send it on an open instance.
- **Any other state.** The instance is not open yet, or it is a child that was open and
  [loads the database again](replication.md#when-a-child-loads-again). For the first, call
  `OpenAsync` or await the call already made. For the second, do nothing. Send the write once the
  state is `Ready`.

### Looking up a write

Call `await database.GetOperationStatusAsync(id)`. A connected child asks the master. A lookup
does not prove that a child has applied the write.

| State | Meaning |
| --- | --- |
| `Committed` | `Result` holds the original write result, and `CommandChanges` each update command's outcome in order, even across a batch. For a dependent read, wait for the result's position with `WaitForPositionAsync`. |
| `Rejected` | `Error` gives the original refusal, with `OperationIndex` and `IndexName` when they apply. A repeat will not check the condition again. |
| `Pending` | A MemoryOnly master admitted the write. It may still be running or need an explicit repeat to finish. A durable master answers `Unknown` until the write commits. |
| `Unknown` | No answer is available, for example on a disconnected child, after a lost status reply or while PostgreSQL does not confirm. The write may have committed. Ask again on a connected node, or once PostgreSQL confirms again. A durable master also answers so for a write that PostgreSQL does not have: if the answer stays, [repeat the request](#repeating-the-original-request). For a write made under an advisory lock that you have lost, see [after the loss of a lock](advisory-locks.md#after-the-loss-of-a-lock) instead. |
| `Expired` | The ID can no longer resolve the outcome. Check your application's state before a new write. |

### Repeating the original request

For a pending or unknown outcome, resubmit the same write with exactly the same inputs and
pass the original ID as `repeatOf`. Every write has this overload: the writes of a set,
`CommitAsync` of a batch and of an update.

```csharp
const long key = 42;
var original = await database.Set<User>().DeleteAsync(key);
await database.Set<User>().InsertAsync(new User { Id = key, Name = "Ada" });

var repeated = await database.Set("User").DeleteAsync(key, repeatOf: original.OperationId);
Console.WriteLine(repeated.Changed); // False. The first delete found no user.
```

The repeat returns the original outcome at the original position; Ada is still there. A call
without `repeatOf` always submits a new write with a new ID, even when its request is the same.
A default ID is an `ArgumentException`. Keep the spelling, numeric types, expected revisions
and command order of the original, and rebuild a submitted update or batch from its original
inputs. The version that a replace or a delete given the entity checks is part of the inputs;
the version that an insert or an upsert ignores is not. A repeat that finds the original
committed writes back the version that write produced. Cancelling a repeat cannot stop an
earlier attempt.

A token cancels only its own call. A write you cancel before it runs ends in
`OperationCanceledException`: your call was withdrawn and nothing was executed. A repeat that
was waiting on that attempt is not cancelled. It ends with `Unavailable`, also with nothing
executed: repeat it again with the same ID, and the write runs at most once. See the
[retry sample](../../src/Moltaro.Lattice.Samples/Replication/OperationRetrySample.cs).

If the calling process might stop before it receives a reply, set `OperationSubmitting` to
save `id.ToString()` outside the process before each write can execute, and recover it with
`LatticeOperationId.Parse`. The callback runs once per new write, outside engine locks, and
concurrent writes can overlap, so keep a record per request. If it throws, that write fails
with that exception and does not execute. On a durable master that has as many writes under
way as it takes at once, and for a delete when memory is full, a write first waits for room to
start: it gets its ID, and runs the callback, once it has that room. One refused before then,
with `Unavailable`, has no ID and never executed, so submit it again as a new write. A write
through a child gets its ID, and runs the callback, as soon as it is submitted. The ID is
enough for a lookup; to repeat, save the original inputs too.

### How long outcomes are kept

- `OperationRetention`, 15 minutes from first admission by default, is how long the master
  can answer for an ID. On a durable master it counts from when the master prepares the
  write for PostgreSQL, before the commit, so a slow commit uses part of it: a write prepared
  at 10:00 whose commit returns at 10:04 can be resolved until 10:15, eleven minutes after
  its commit. A write that never committed can be repeated with its ID for the retention,
  counted from the start of the ID's generation, a minute the master issued: up to two minutes
  before the ID was made, more on a child that is behind its master. A write that has been
  admitted is never refused as expired while it waits for its outcome, however long that
  takes. A repeat does not extend the retention. When
  a lookup or a repeat reports that the ID expired, check whether the write took effect
  before you submit a fresh one: a fresh write gets a new ID and may apply the change twice.
  A MemoryOnly master keeps outcomes within `MemoryLimit` and loses them when it closes; its
  replacement starts a new history.
  A durable master keeps them in PostgreSQL, and a reopen keeps the original expiry.
- `OperationAdmissionTimeout`, 20 minutes by default, bounds the wait for room to start a
  durable write, for an earlier attempt with the same ID, or for space to keep a single
  delete at a full budget. When it runs out, joining an unresolved write gives
  `IndeterminateOutcome` and a write that could not start gives `Unavailable`: a new write
  then has no ID and never executed, so submit it again as a new write. A longer value rides
  out a longer burst of writes; callers then wait that long to learn that the master is full.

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
- The window of a new ID has to hold the sum of three times: two minutes, for which a child
  gives new IDs of one generation; the master's `SlowPeerTimeout`, how far behind its master
  the child's stream can be; and the child's `SlowPeerTimeout`, how long its write can take to
  reach the master. Keep that sum within the master's `OperationRetention`: three minutes
  against fifteen by default. Raise `OperationRetention` when the two timeouts together are
  longer than 13 minutes. Beyond it, a write that reaches the master late can be refused with
  `OperationExpired`; it was never executed.
- With the default `OperationRetention`, a child that builds its indexes for more than about 12
  minutes can meet the same refusal right after it is `Ready`, until it has caught up with its
  master. The write was not executed. Submit it again as a new one after a short pause, or on the
  master: at once, the child can meet the refusal again. If your builds take that long regularly,
  raise `OperationRetention` on the master well above that time.
- The same refusal can follow an [absence of the standby](hosting.md#when-the-standby-is-away) of about
  `OperationRetention` or longer, although the sum fits. A child marks each new write with a time that
  its master gave it last, and after such an absence that time is over. Here too the write was not
  executed: submit it again as a new one after a short pause. An `OperationRetention` well above the length
  of such an absence, up to one day, avoids it.

After a confirmed commit the child waits separately for local application, up to
`SynchronizationTimeout`, 10 seconds by default. Losing the master does not end this wait: the
write succeeds if the child is back in time. If the time runs out, or the child closes or faults
first, the write ends in `SynchronizationTimeout` with its `CommittedPosition`. Do not submit the
write again; wait for that position on a node of the same history before a dependent read.

Increase the child's `SlowPeerTimeout` (at most one day) if large batches routinely need more
time; a stalled write is then detected later. Keep the sum above within the master's
`OperationRetention`; otherwise such a write can be refused with `OperationExpired`.
