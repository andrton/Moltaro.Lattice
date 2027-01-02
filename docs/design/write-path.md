# How a write is executed: one at a time, grouped at the persistence step

An explanation for a reader who uses the database or wants to understand it, not a
specification. The rule itself is in the
[milestone contract](milestone-1-engine-contract.md#write-coordinator-and-revision-semantics);
an animated version of this page is [write-path.html](write-path.html). How reads are
protected while writes run is explained in [epoch-protection.md](epoch-protection.md).

The engine supports MemoryOnly and PostgreSQL. The
[held step](#writes-when-the-persistence-step-is-slow) used in tests
makes the order of waiting writes observable. A
[Durable master](#postgresql-admission-and-commit) commits each group
in one PostgreSQL transaction.

## What a write has to guarantee

Every write of the database takes a place in one order. Its place is its *position*,
and three things rest on it: a child applies the master's changes in that order, a
wait for a position lets a caller read what it has just written, and a revision tells one
state of an entity from the next. So somewhere every write has to pass a single point, one after
another.

Any number of threads may write. What is single is that point.

## The idea

> A write is prepared and published under one lock, one write at a time. Writes are
> gathered into a group only where something slow has to happen: at the persistence step.

A MemoryOnly write can go straight through in one hold of the lock.
A Durable master collects arrivals for admission while the previous
group waits for storage. It can share the cost of each transaction
across several calls.

## The parts

- **The lock of the writes.** One per database. Whoever holds it is the only one
  changing the database. Reads never take it.
- **The open group.** The writes that are prepared and wait for the persistence step.
- **The persistence step.** Makes a group durable and gives its writes their positions. In
  memory only it completes at once. With PostgreSQL it is a commit, which takes time.
- **Publication.** The moment readers can find the new state, and the position of the
  database moves on.

## A write when persistence takes no time

1. The calling thread takes the lock of the writes.
2. It prepares the write: looks the key up, checks the condition of the write (for an
   insert, that no such entity exists; for an expected revision or version, that it still
   holds),
   and encodes the values into memory that no reader can see yet.
3. The persistence step completes at once and gives the write its position.
4. Still holding the lock, the thread publishes the write and releases the lock.
5. The call returns the result.

Nothing is handed to another thread, and nothing waits.

## PostgreSQL admission and commit

The master serializes access to the provider session in one turn. A
wait for the turn has a bound counted from the last progress of the call
that holds it; when the bound passes, the writes that wait for it end with
`Unavailable` and the master stays Ready (the engine contract, "How a
failure of the store ends"). A group whose callers were told that its outcome is
unknown, while the store answers and does not confirm, keeps the turn until it is
settled, so nothing else of the master is sent before ("A store that answers and does
not confirm", there). At most 32
durable operations are active from admission to commit. With no room,
the submitting call waits outside admission using the admission
deadline and the caller's cancellation token; a forwarded request waits
no longer than its own deadline
([the time left](milestone-1-engine-contract.md#the-requests-of-a-child-on-the-master)).
A retry can join its active operation. An outstanding caller still retains its submission.
A forwarded request that the master has already decoded still counts
against the memory budget while waiting.

A write made on the master takes its operation ID once it has its place of
admission, in a generation the master has confirmed. Its attempt is registered then, so that
a repeat of the ID joins it, and `OperationSubmitting` gives the ID before the write can
start; the write is prepared under the write lock once the callback returns. A write
refused while it waits for its place has no ID and never ran the callback, so a caller
that saved no ID resubmits it safely as a new write. A retry or a forwarded request first
looks up its receipt in a session turn and replays a stored result without executing. Either one
reserves its estimate at its first try, and a refusal goes through the
[resolution](#the-refusal), as on a MemoryOnly master. Only a single
delete whose estimate does not fit when it arrives waits for the
reserve for one delete in place of its place of admission; a new delete takes its ID only
after that wait. A group of
prepared writes is then committed in one transaction: the admission
state, a receipt for every operation, the journal entry of every
success and the counters. There is no separate admission transaction;
the receipt is the durable admission. The master never waits to fill a
group. At the handoff it checks cancellation; an admitted operation never
expires before its outcome, since the admission state keeps the range of its
generation while it is active. It releases the lock before waiting
for PostgreSQL. A rejection gets a receipt without advancing the
position. See the
[retry protocol](operation-retry-protocol.md#one-durable-transition).

The PostgreSQL provider sends the transaction with its `BEGIN` and
`COMMIT` in one batch, so a group costs one round trip and one WAL
flush. It sends up to 32 rows per statement using array parameters,
assigns positions in decision order and writes the journal fragments
at those positions. A statement carries at most 2 MiB of journal
payload; further statements stay in the same transaction. Each
statement checks the number of rows it changed and raises an error
when it differs, and an error skips the `COMMIT` sent behind it.

The master publishes successful writes in position order only after
confirmation. If the result is uncertain it stops serving and the caller
can reopen the store and check the operation ID. A new master rebuilds
state from the journal before opening the listener.

## Writes when the persistence step is slow

The following example uses `HeldPersistence` in the tests and
measurement program. Holding a group after preparation lets the
next group prepare concurrently with that wait. It isolates the
ordering rules from the PostgreSQL transaction.

1. A group is in the persistence step. The lock of the writes is free meanwhile: the wait
   for persistence happens outside it.
2. Another caller takes the lock, prepares its write as above, puts it into the open
   group and releases the lock. It now waits for its result.
3. More callers do the same. A group holds at most 32 writes or 8 MiB; a larger write
   forms a group alone. A group never waits to fill: it takes what is there.
4. The persistence step completes. The writes of its group are published in order, each at
   its own position, and their callers get their results.
5. The open group goes to the persistence step, as one commit.

One slow commit is thus shared by all the writes that arrived while the one before it
ran. The more callers write, the larger the groups, and the less each write pays for
persistence.

## Two writes to one entity

A write is checked against the *published* state. If an entity has an earlier write
that has not completed, a later write to the same entity cannot be checked correctly,
so it waits behind that one, first in first out, and holds nothing while it waits. Not
completed means prepared and not published yet, or itself still waiting its turn.

When the earlier write completes in any way, published, refused or cancelled, the later
one takes its turn and is checked against the state that is published then. So a later
write never overtakes an earlier one, whatever became of it.

When persistence takes no time this happens only while a write refused for lack of memory is
being settled, and when the writes it held back are prepared together at its end: otherwise
a write is published in the same hold of the lock that prepared it.

A unique index is the same question across entities. A write whose value a published
entity holds is refused at once, unless that entity has a write prepared and not published
that gives the value up, a delete or a key move; a write whose value a write of another
entity, prepared and not published, takes, an insert or a key move, cannot be checked
either. In both cases the write waits for that one write, holding nothing, and when it
completes in any way the waiting write is checked again from the start against what is
published then. The write it waits for waits only for its persistence step, so the wait
always ends. When persistence takes no time this happens only when the writes held back
while a write refused for lack of memory is settled are prepared together at its end:
otherwise a write is published before the next one is prepared.

The two waits are one wait for another write (`PendingWriteStateEnum.WaitingForWrite`): the
waiting write holds nothing, stays first among the later writes of its entity, and when the
write it waits for ends in any way it is started again from the beginning, so it waits again
behind whatever then shares an entity with it, and is checked against what is published
then. No two writes wait for each other: a wait for an entity goes to a write admitted
earlier, and a wait for a value to a prepared write, which waits for nothing but its
persistence step.

## A write batch

A batch is one write with several changes: one admission, one preparation, one place in a
group, one position. A group never splits it, and it is never refused for its size: like
any write, only a batch that does not fit into the memory beside the stored data is refused,
as a whole, before anything is written.

- **Members are captured before commit.** The engine encodes a complete write to a
  root when the application adds it, outside the writes lock. An update already holds
  a snapshot of each command. The batch checks the copied content and the layout at
  addition and consumes the update on success. A child encodes the commands when the
  batch commits.
- **The builder owns its inputs until submission.** One caller builds the batch.
  Both disposal and submission detach the operation array and discard the set of
  keys used to detect duplicates. The count survives both paths. Disposal before
  submission returns the local [reservation](storage-and-maintenance.md#the-memory-budget)
  immediately. Submission transfers the operations and the reservation to the write.
  Disposing the builder then has no effect on the write or its command results.
- **Prepared as a forwarded write is.** Member by member, in their order, the key is looked
  up and the condition checked. The master places a complete root or prepares an
  edited root from the current one and the member's ordered commands. Then all the
  changes reserve together, each index once for their sum, and the unique indexes are
  checked on the state the batch leaves: two
  members may exchange values, and a delete frees a value another member takes. Which member
  fails is judged in two phases
  ([Q58](../work/open-questions-answered.md#q58-which-member-of-a-batch-is-the-failing-one-when-two-of-them-claim-one-unique-value)).
  First each member against the state before the batch, in their order: the first member
  that fails a condition of its own, a revision or a key that must be absent or present, is
  reported. Only when every member passes are the unique values judged, on the state the
  batch leaves, which does not exist before: of the members that violate one, the
  lowest-numbered is reported. So of two members that claim one value the later is
  reported, since the earlier alone would be accepted; against a published owner that no
  member frees, the member that claims its value; and of the indexes one member violates,
  the one declared first in its entity type. A failing member refuses the whole batch and
  reports its place.
- **Waits as one write.** The entities of a batch are one set. A batch waits for the latest
  earlier write, not completed, that shares an entity with it, and a single write whose
  latest earlier write of its entity is a batch waits for that batch; two single writes
  keep their chain. Batches of the same entities in opposite orders never wait for each
  other in a cycle.
- **Asked through its claims.** Validation sorts the values set in each unique index
  and the handles of the owners it frees. A batch that can wait for persistence
  keeps the sorted root addresses and handles before validation reuses its scratch.
  Later writes use binary search from the first question (`Engine/Entities/UniqueClaims.cs`).
  A batch with only one change answers directly, even if it also has no-op members.
- **Published whole.** Its changes are published at one sequence as one publication (below),
  and its transaction carries one effect for each change, with the member mark of the state
  it makes ([below](#what-the-executor-does)).
  A partial effect carries the commands that changed the entity and the sequence of the
  root they extend. The successful result gives the outcome of every submitted command,
  including no-ops.
- **Revisions of their own.** The members share the position of the batch; the number of a
  member is part of its revision, from 1 in their order for a batch of two or more, 0 for a
  single write and for a batch of one, whose revision is then that of a single write
  ([milestone contract](milestone-1-engine-contract.md#write-coordinator-and-revision-semantics)).

**Why a write that starts again never chains behind the wrong write, and why the waits end.**
The coordinator keeps writes waiting for preparation or publication in the
order in which it admitted them to the write path. A new write looks up the latest
waiting write of each of its entities. When a write wakes, later writes may be waiting
behind it. It follows the predecessor link at its own place for each entity instead.
The latest of those earlier admissions is the next one to wait for (`FindLastSharing`).
For example, after a batch of A and B loses its predecessor on B to cancellation,
it must still wait for the older write on A, even if a later batch now covers both.

- *It never chains behind a write that already has a later one.* Chains link single writes of
  one entity only. Say a single write W starts and finds the single write L, and L already has a
  write X behind it in its chain. X is a single write of the same entity, admitted after L. If X
  was admitted before W, X lies between L and W in the list, so W has a predecessor
  later than L. If X was admitted after W, then W was in the list when X started,
  later than L and of the same entity, so X found W, not L, and chained behind W or waited for
  it. Either way L has nothing behind it when W finds it, so W takes the place right behind L,
  and the writes that were chained behind W, while it waited, stay behind it.
- *No two writes wait for each other.* A write waits in a chain, or for the write it shares an
  entity with, only for a write admitted before it, since the search goes back from its own
  place. It waits for a value only for a write that is prepared, and a prepared write waits for
  nothing but its persistence step. The writes being resolved after a refusal for memory wait for
  writes admitted before them or for prepared writes, and the writes they defer wait for them,
  which were admitted earlier. So every wait goes to an earlier admission or to a write that waits
  for nothing, and a cycle would need a wait to a later admission that is itself waiting: there is
  none. Every wait ends when the write it waits for ends, and that one ends because the writes it
  waits for are earlier still, down to a write that waits for its persistence step alone.

## How a publication is made

A publication installs what the preparation made, and nothing else: it obtains no
memory, grows no index, adds no root entry and runs no code of the application, because
the preparation took and reserved everything it uses. One part makes it, on a master for
a write and on a child for what it receives from its master
(`Engine/Entities/ChangePublisher.cs`). A master publishes the one change of a single write
or the changes of the members of a batch; a child publishes every change of a transaction
at once, or one root of its load. A
publication at the sequence s has three steps:

1. **The stores before the position.** First the new entries of the secondary indexes of
   every change, of an insert and of a replace that moves a key, in an index over the members of a
   collection one for each key that came, each by the one store of its tree ([ordered index](ordered-index.md#the-entries-of-one-write)); a search that
   finds one checks it against its root. Then, change by change, the stores of each entity
   with the stamp s: an insert installs its root, then its root entry, with the stamp s and
   the state Live stored last, then its entry of the primary index, which publishes both to
   a read by key. A replace stores the mark of a write in progress in the root entry, then
   the new root, then the stamp s. A delete stores the mark, then the state Deleted, then
   the stamp s.
2. **The position.** The position of the database becomes s, once every entity of the
   publication is stored. A root of a load has no position of its own: the end of the load
   sets it.
3. **The stores after the position.** A delete removes its entry of the primary index, and
   a replace and a delete take their old entries out of the secondary indexes, or rewrite
   an entry whose key is equal in other bytes. Those of the indexes over the members of a
   collection go first, of every change, before anything is retired. What they replaced or
   deleted is retired once its entries are gone, and freed once no read can reach it.

Each store is a release, so a read that sees one sees every store before it, the values
the preparation wrote included. A read does not take a stamp above the position of the
database, which it loads right after the stamp ([the arena
protocol](arena-protocol.md#the-stamp-of-a-root-entry)), and the position is s − 1 until
step 2, so a read never returns a state at a position at which the master did not have it,
and never an entity of a publication in its new state before its position:

- A read that finds an inserted key before step 2 finds the stamp s above the position
  and waits for it; one that misses it read s − 1 before its lookup.
- A read of a replaced or deleted key returns its old state only if the mark was not
  stored yet when it loaded the stamp the second time; the mark comes before the
  position, so that read saw the position s − 1 or earlier.
- A read that finds the mark, or the stamp s before step 2, backs off until the position
  is s; then it reads the new root, or the state Deleted at s, with the position s or
  later.
- A read that misses a deleted key does so after step 3, at s or later.

A read that begins at or after step 2 sees every entity of the publication in its new state,
also while step 3 is still taking the old entries away: a search passes over an old entry by
its root. A search or an enumeration that runs across the publication may return some of its
entities as they were before it and others as after, as separate reads may
([ordered index](ordered-index.md#how-a-range-is-walked)).

A read waits only when it meets an entity of the publication, for as long as the
publication takes in memory, which for a batch and for the transaction of a child grows with
its changes (exception X6). A delete of a key that is absent changes no entity and publishes only its
position. Once step 1 has begun nothing can fail but a defect, or the fault point a test of
the engine arms between steps 1 and 2; either faults the database, and a read that backs off
then gives up with `Unavailable` instead of waiting for a position that will never come.

### Waiting for a published position

Under the lock of the writes, step 2 publishes the coherent sequence in
`PositionClock` by an interlocked exchange and then reads the lowest registered target.
Only when that target is reached does it take the clock's gate, sample monotonic time
and record it as the first reach of the targets reached; with no wait registered a
publication takes no lock. Later publications leave that sample intact. Each
waiter of a target compares the shared sample with its own deadline. The budget
starts before registration, and a sample at the deadline counts as timely.

A registration writes its target and the lowest target under the gate, makes a full
fence and then reads the sequence; a publication writes the sequence and then reads the
lowest target, behind the full fence of its exchange. Each writes one place and then
reads the other's, so at least one sees the other: the registration finds its sequence,
or the publication finds its target. A registration that finds its sequence samples time
after reading it. The wait can succeed if that observation is within its original
budget and its token has not been cancelled. An already satisfied first check uses the
local sequence and the lifecycle word without a gate or time sample. A forwarded write
waits for its own position on the child, so what a registered wait allocates is kept
small: 616 bytes on .NET 10, with its target, its signal, its timer and one asynchronous
method. With 16 callers on 16 cores just under one forwarded write in a hundred meets a
garbage collection, so their 99th percentile stands at that edge: 160 bytes more for a wait
made it 15% longer.

A publisher calls `Wake` after it releases the lock of the writes. Timer delivery is
independent of `Wake`. A registered waiter reads the target's reach time or the
remaining budget, then the token, then the lifecycle word, and decides by the precedence
of [the lifecycle of an instance](milestone-1-engine-contract.md#the-lifecycle-of-an-instance):
`Closed` and `Faulted` outrank the token, and while the instance is healthy a cancelled
token takes precedence over reach or expiry. The token can already be
cancelled while another callback delays notification. When the token callback resumes
the wait, the clock reads the lifecycle word before propagating cancellation.

The target of a wait is the sequence of its position once the position belongs to what the
node holds ([below](#the-leadership-of-a-position)). A child waits for a position whose
leadership it does not know with the target 2^64 - 1, which no publication reaches, so
only its deadline, a cancellation, a mark or another line of leaderships ends that wait.

The loss of the master decides nothing and wakes nobody: the child may come back in time. A
child that comes back after a failover of its master takes the new line of leaderships before
it publishes anything under it (`PositionClock.Continue`), and every registered wait is
completed. The line is set in the hold of the gate that takes their targets: a wait that
registers with the new line comes after that hold and keeps its target. Each compares the
line it registered with to the one in force after it has read the evidence of its reach, and
when they differ it decides again whether its position belongs to the new line: it ends with
`HistoryMismatch` or registers again within the budget it began with. So none is reached by the same sequence of another leadership. A child that comes
back to the same leaderships changes no wait. A line is told from another by its object: each
change brings a new one, and none returns to a clock.

A child that [loads again](milestone-1-engine-contract.md#loading-again) has a clock for each
load. When the old load has ended, its clock is told the next one (`ContinueWith`) and completes
every registered wait. Each goes on with the next clock and is decided again: it ends with
`HistoryMismatch` when that clock has another history or a line the position does not belong
to, and otherwise registers within the budget it began with. The new clock publishes while the
load is still incomplete, so a wait registered during the reload has the target 2^64 - 1. Once
the child is Ready all waits are completed once more and registered with their own target. So a
wait succeeds only when the reads of the new load see its position. A wait that begins when the
child is Ready and before that wake is completed by it too, though nothing has changed for it.
Its target has left the clock, where no publication reaches it any more, so a completed wait
whose target was not reached registers again, within the budget it began with.

Close sets `Closed` in the lifecycle word first; from then on new reads, and new
submissions to the forwarder of a child, are refused. Then it takes the read mark, and
the master closes its operations barrier, which tracks admitted writes until they
reach their outcomes. The child's operations barrier stays open until after the wake
of the waiters and the cancellation of its open, allowing application of the master's
transactions to continue up to then.

A fresh uncancelled position wait that observes `Closed` reports
`ObjectDisposedException` through its task: the position clock decides it at the call,
the token first. A synchronous read that observes `Closed` throws
`ObjectDisposedException`. A reached-position check still registers no waiter and samples
no time.

After setting `Closed`, close wakes the position waiters outside the state lock
(`PositionClock.WakeAll`). A registered wait whose outcome is still undecided at
`Closed` reports `Unavailable` even if cancellation, `Wake` or the timer resumes it
before that wake. A result decided before `Closed` remains available to the
caller. A forwarded write whose master reply has arrived and whose wait for its
application on the child has not ended in success when the child closes ends in
`SynchronizationTimeout` with the committed position, as at a fault or a timeout
([replication and
hosting](../decisions/replication-and-hosting.md), "Completion of a write forwarded
through a child"). Successful completion of `CloseAsync` follows the end of protected
operations and the release of the instance's native memory.

A wait can succeed on expiry when its target was reached in time, or time out when
a late publication arrived before the timer ran.
The sequence store and timestamp sample are separate operations. A scheduling pause
between them can move the sample past the deadline. The clock then reports timeout
because it lacks timely evidence. A wait reads the lifecycle word before returning
success. A fault already marked there causes `Unavailable`, also before the wake that
follows the mark has reached the clock.

When the master has confirmed a forwarded write, an application timeout reports the
committed position and the missed synchronization deadline. The child may have
applied the position by the time the caller observes the error. The underlying failure
identifies a fault or the close when one of them ends the wait early.

The clock gate protects in-memory waiter bookkeeping and its order is always the
lock of the writes followed by the clock gate. A waiter takes only the clock gate
and waits outside it. The notifying thread holds neither lock when it completes
signals.
The [session-consistency decision](../decisions/session-consistency.md) owns the
guarantee exposed to the application.

### The leadership of a position

A position names the leadership that wrote its sequence, and the
[decision](../decisions/session-consistency.md#a-position-names-its-leadership) says what a
wait does with it. A node keeps the leaderships that wrote something as one immutable line
(`LeadershipLine`), each with its start, and `PositionClock` holds the rule once, for a
wait of a caller, of a local write and of a forwarded one.

- **From the store.** The transaction of an open advances the leadership number and then
  enters the leadership with the last committed sequence as its start. The entry is a
  statement after the advance: the advance waits for a commit of the earlier master still
  under way, and only a later statement sees it. An entry with the same start is replaced,
  since its leadership wrote nothing, so a master that crashes at each start leaves one
  entry. The last 1,000 are kept, the one of this open among them, 16 bytes each.
- **To a child.** The line travels in the reply to the Hello, and nothing else on the wire
  names a leadership. Within a connection it does not change, so each side finds the
  leadership of a sequence in its own line. A child that comes back takes the line of the
  new answer. The master resumes it only when its position belongs to that line, so what
  the child holds keeps its meaning.
- **A read of the position** takes the sequence first and the line after it, without a
  lock: a line is set before the first publication under it.
- **What it costs.** A search starts at the newest leadership, so a write and the local
  status find theirs at the first step. Only a sequence of an earlier leadership, in a
  repeat or in a wait for an old position, looks further.

**Why half of the number is random.** The number is one 64-bit value: its high half
advances at each open, its low half is drawn at random by the engine. The order alone does
not name a leadership. A standby that did not receive the last open holds the number from
before it, and its next master advances to the number the lost leadership had. Both would
then write under one number, and a position of the lost one would look like one of the
other. The random half tells them apart, and it strengthens the fence of the store, which
compares the whole number. The engine draws it, gives it to the provider with the open and
checks it in the line it gets back, so a provider that forgets it fails at the first open.

## Inside the coordinator

How the coordinator of a master (`Engine/Writes/WriteCoordinator.cs`) and its executor
(`Engine/Writes/WriteExecutor.cs`) make the path above, for a reader of the code. The head
of each type keeps what it is for, what it guarantees and what protects its state; this
section walks through it.

### One write, and a group

When the persistence step completes at once, as in MemoryOnly, a call takes the lock of the
writes once. Under it the write is admitted, prepared in place (`WriteExecutor.TryPrepare`:
lookup, condition, encoding, reservations), handed to the persistence step as a group of one
(`IPersistence.CommitAsync`, called under the lock: it only takes the group) and, since that
task is complete, published in the same hold. The call releases the lock and returns the
result itself: no other thread touches the write.

A group whose persistence step did not complete at once is in the persistence step until its
task completes; the writes prepared meanwhile wait in the queue of the prepared writes, and
their calls return their tasks. The thread on which the persistence step completes takes the
lock, publishes the group in its order, gives its writes their outcomes, prepares the writes
that can be prepared now, and hands the next group to the persistence step: at most
`CommitGroup.MaxOperations` writes or `CommitGroup.MaxEncodedSize` bytes from the head of the
queue, a larger write alone. Whoever holds the lock and finds no group in the persistence
step and prepared writes in the queue hands them over before it releases the lock
(`StartReadyAndCommit`): either a group is in the persistence step, whose completion will
dispatch the queue, or the queue is empty when the lock is released. The writes of a group
take consecutive positions from `CommitOutcome.FirstSequence`, in its order.

### The order of writes to one entity

The master establishes order at admission under the write lock. In
Durable mode a caller waiting for room may already have returned a
task. It has no place in that order yet. A caller that needs one
change to precede another awaits completion of the first write.
After admission a write may be prepared, dispatched or waiting for
a predecessor. The chain of an entity
(`PendingWrite.EarlierOfEntity`, `LaterOfEntity`) holds the writes that wait behind its
latest write, first in first out. `WaitingEntities` uses the schema comparison for each
key. Its hash set indexes the last waiting member per entity. Earlier and later links
are held on the record for a single write or in an array for a batch. Removing a
member reconnects its neighbors. The global list still orders memory refusals.

A call with no earlier waiter skips the lookup. The last departure releases the
hash set. If its array cannot grow, or a memory refusal reaches its last try, the
coordinator returns the index and follows the global list backwards from the same
place until the list drains. This costs a linear search under pressure and lets a
write that can free memory keep its place.

Publication, refusal, cancellation and failure all start the next write in the
chain under the same lock (`AdvanceChain`).

### One way to wait for another write

A batch that shares an entity with an earlier write and a write that needs a
unique value held by another both join the holder's queue
(`PendingWriteStateEnum.WaitingForWrite`, `PendingWrite.Holder`).
The holder's completion makes its waiters ready in the order they joined
(`MarkCompleted`, `ReleaseWaitersOf`). Each starts again from the beginning
(`Start`). The prepared, deferred and holder queues each link a write to both
neighbors for direct withdrawal.

### A large write and the unfair lock

A write holds the lock while its values are copied into the arena, so one write of a large
entity holds every other write back for as long as its copy takes; reads are not held back.
The lock is not fair: a caller that releases it and takes it again at once may pass a caller
that waited. What is kept against the unfair hand-over is narrow: a write larger than
`CommitGroup.MaxEncodedSize`, the bound above which a write forms a group alone, gives its
processor up once (`Thread.Yield`) after its call released the lock, so that a caller the
release woke can take the lock before the large caller takes it again for its next write. It
makes that pass rarer and does not bound it; [what it costs](#what-it-costs) gives the
measurements, and why a gate that hands the lock over first in first out is not used.

### Cancellation

The rule is in [mutation commands](../decisions/mutation-commands.md), "Cancellation at the
commit boundary". In MemoryOnly dispatch is the call to
`IPersistence.CommitAsync`. In Durable mode it is the dispatch of the
transaction of the group. A write cancelled before it leaves nothing
stored, and a retry executes it once until the retention window from the start of its
generation ends.
Dispatch ends the caller's ability to cancel.
Until dispatch the token of a write is honored at every wait — chained, deferred, waiting for another
write, prepared and in the queue, waiting in a resolution for the writes admitted before it,
for the writes in flight or for the reads that hold retired memory — and when its
preparation ends, also a preparation the arena refused. The cancellation of a write that
waits in a list or in a resolution hands its withdrawal to the thread pool
(`PendingWrite.Execute`, `Withdraw`), so that the thread that cancels never takes the lock
of the writes: there the write leaves its list, gives back what it prepared, starts the
next write of its chain, and its call ends in `OperationCanceledException`.

The coordinator never makes a cancelled write run before that thread of the pool runs: a
prepared write whose token is cancelled is withdrawn when a group is formed instead of
being taken into it (`FormGroup`), as the work item would withdraw it, and a write that
waited in a chain or in the deferred list is ended instead of being prepared when its turn
comes (`Start`); either way the next write of its entity starts in the same hold, and the
work item finds the write ended and does nothing. A write whose resolution waits for reads
looks at its token in that wait itself. From the dispatch on the token is not looked at,
and the call returns the real outcome, or `IndeterminateOutcome` when the master could not
learn it in time.

### The refusal

The rule is in [write admission](../decisions/write-admission.md): a write is refused for
memory only when it does not fit beside the stored data, never for memory other writes hold
for a time or that is retired and not freed yet. A write the arena refuses has given back
everything it prepared (`WriteExecutor.TryPrepare`). It frees what is
retired and tries again. If refused again, it proceeds alone and holds
no prepared memory.

On a MemoryOnly master a fresh write also needs a place in the table of operation results
(`OperationReceipts`). When that place needs a page the budget refuses, the write is
admitted all the same and takes its place at the start of its first try, before its
estimate (`OperationReceipts.TryPlace`), so that a refusal of the page is a refusal for
memory like that of the arena and goes through the same resolution. Receipt storage counts
against the budget once a receipt has its place; until then the receipt is part of the
waiting write, like its other bookkeeping, and the number of such receipts is the number of
writes waiting. A repeat finds it and joins the write. A write that ends without its place
leaves no receipt and is not bound to its operation ID, like a refusal before admission: a
refusal for memory after the resolution, a cancellation or a deadline. Its ID is then
Unknown, and a repeat joined while it waited gets its outcome, or `Unavailable` when the write
was withdrawn. Once the receipt has its place, a transient refusal stays bound to its request.

On a Durable master a write also needs the buffer of its journal entry, whose length is known
exactly only once the write is prepared: the image of an inserted or replaced root exists only
then. So the last step of a preparation that ends prepared, at every try, measures the entry,
its header, the envelope and body of each effect and its digest (`Journal.Length`), and
reserves what the pieces of its buffer charge (`WriteCoordinator.TryReserveJournal`). The
pieces follow from the length alone: every piece but the first holds `TransferBuffer.PieceSize`
bytes, the first what they leave over, so an entry within one piece charges
`MemoryBudget.ArrayBytes<byte>` of its length (`JournalBuffer.Charge`). A refusal gives the
preparation back, as a write that waits for a claim does, and is a refusal for memory: it goes
through the resolution below. The reservation belongs to the prepared write. `Journal.Encode`
takes it over and charges nothing new, and `Journal.Release` gives back what the pieces charge,
which is the charge of the length the preparation measured, once the provider's borrow ends,
also after a definite failure of the group. An entry not as long as that length is a defect of
the encoding: its write fails with `Unavailable`, and the others of the group go on. A write
that is never encoded, because it was withdrawn, cancelled or met an exhausted counter, gives it
back with the rest of its preparation (`WriteCoordinator.GiveBack`). An entry of no change or of
one delete keeps its fixed envelope, which the estimate covers and which is not charged, so the
reserve for one delete needs no journal bytes. Encoding a group therefore refuses nothing for
memory; only an exhausted counter or that defect withdraws a write there. The sequence and the
stored IDs of inserts are still assigned then.

In a database with an index over the members of a collection one step follows that one, on a MemoryOnly
master too: the reserve for one delete rises to what a delete of the entities the write leaves can need
(`WriteCoordinator.TryRaiseDeleteReserve`; [the memory budget](storage-and-maintenance.md#the-memory-budget), "The
reserve for one delete"). A refusal gives everything the preparation took back, the journal charge included, and is a
refusal for memory as well. A delete raises nothing, so the try with the reserve open never comes here.

Each coordinator owns one `MemoryRefusal`. The write lock protects the
active write and the FIFO of deferred writes. This object also runs the
reader wait on the thread pool. `PendingWrite.Execute` handles withdrawal.
The coordinator keeps the admission list, preparation and publication
order. Ordinary writes keep the actions to perform after unlocking in a
stack-local `Hold`. On a maintenance fault the coordinator returns a
notification that captures the hold and runs after the caller unlocks.

1. In `WaitingForEarlier` it waits for all earlier admissions to complete.
   The coordinator lists unfinished calls in admission order
   (`_oldestWaiter`, `PendingWrite.Older`). A write completed before its
   first unlock never joins this list. Later writes may still prepare.
   When the last earlier write finishes, `MarkCompleted` advances the
   oldest waiter to the next step.
2. The write becomes active (`MemoryRefusal._active`). Existing entity
   dependencies take precedence, including `WaitingForWrite` for overlapping
   batches. Only later writes otherwise ready to prepare join the deferred
   FIFO. Writes prepared before this one became the oldest may still hold
   memory in the queue or the group. In `WaitingForPreparedWrites` it
   waits for them to finish. `StartReadyAndCommit` checks after dispatch.
3. In `WaitingForReads`, only `MemoryRefusal.Resolve` may clear the active
   write, even on cancellation or fault. The submitting thread can finish
   this step directly if it still owns the call, no read holds retired
   memory and the write was not forwarded: the receiver of a child's
   connection never resolves. Otherwise a thread pool worker waits outside the lock for
   those readers to leave. Under the lock, the resolver frees retired
   memory and tries again. Every index gives back its standing reserve.
   The write reserves only what publication can take, without a top-up.
4. If the arena has room it goes on as any write. If not, and the write is a single delete,
   one entity in one call, it tries once more in the same hold, on the publishing thread,
   with the reserve for one delete open (`TryPrepareReserved`): the budget lends this thread
   up to the bytes of the reserve beyond its limit, a part of the headroom of a master that
   no structure takes (`MemoryBudget.OpenReserve`), and an index node that finds no free
   slot of its size takes one of the blocks the arena holds for one delete, before any
   region or segment (`Arena.HoldNodeBlocks`;
   [the memory budget](storage-and-maintenance.md#the-memory-budget), "The reserve for one
   delete"). The bytes count no segment, and the budget lends nothing to one or to the
   growth of the table of segments (`MemoryBudget.TryReserveWithinLimit`,
   `TryReserveAfterReadsWithinLimit`). The reserve closes in a finally, before anything
   else of the hold runs, so no other thread, no other write and nothing of the delete after
   its preparation takes from it. A write batch never takes it, also one of deletes alone.
5. A write that still has no room is refused with `WriteRejected` and `Limit` `Memory`, has
   had no effect and never runs later, and every pool is left at the lesser bound of the
   writes prepared, none: what an index took for it went back to the arena with its
   withdrawal, not into its reserve, and what it took from the held blocks went back to
   them. For a single delete only what the reserve does not count can bring this about: its
   bytes bound what a single delete of an entity stored can charge beside its nodes, and its
   blocks the nodes a delete can take, since every class that has a node holds all its
   blocks. Either way the resolution ends, and the deferred writes start at once, in their
   order.

The reserve for one delete is whole again once the delete that took it has completed, which
releases its estimate, and what it retired is freed after the reads, which gives the arena
back its blocks. The nodes the pools of the delete took and did not use go back to the held
blocks, never into a standing reserve: each publication of the delete, one for each entry it
removes from an index, and its withdrawal give back every node above the bound of the changes
still waiting (`Indexes.NodePool`). The delete is prepared while nothing else waits, and writes
are published in the order of their preparation, so those are the next publications of a
pool. A ring of the queue of what is retired that grew on the bytes lent goes back to its
length once a drain empties the queue. A later delete that needs the reserve waits for the
delete and the reads in its own resolution: step 1 for the delete, step 3 for the reads,
before the drain of its last try. While a delete has the reserve, the charge of the budget and its peak may
read above the limit by the bytes of the reserve at most; what the structures hold stays
within the limit.

A write that is prepared otherwise tops the standing reserve of each index it changes up,
once it has all it needs, as far as the arena gives (`Entities.ChangePublisher.TopUp`); a
top-up that cannot be had is not a failure. So the reserves count against the memory limit
and are never the reason of a refusal
([ordered index](ordered-index.md#the-reservation), "The standing reserve").

In MemoryOnly a write completes in the hold of its call, so a refused write is the oldest
and nothing is prepared and unpublished, and the resolution is the plain one: free what is
retired, wait for the reads that hold it, retry, refuse. The exception is the end of a
resolution: the writes it deferred are prepared in one hold and published as one group, and
one of them that the arena refuses there may find writes before it not completed and writes
prepared beside it, and goes through steps 1 and 2 as in a database whose persistence step
is busy. Only the oldest write is resolved, so two writes refused at the same time are
resolved one after the other in the order of their admission.

The wait is finite (exception X6): the writes admitted before it are finite and none of
them waits for it; the writes it waits for in step 2 are finite, no later one begins, and
each ends with its persistence step; a read leaves within a step; no write admitted later
prolongs it. Its token ends it at any step, and the deferred writes then go on. The switch
of the tests runs at the first wait of the resolution of a write, whichever it is
(`ArmWaitSwitch`).

### A value of a unique index

The check against the published state is the publisher's, before anything is reserved
(`Entities.ChangePublisher.TryReserve`). What the published state does not show, the writes
prepared and not published, is decided by the coordinator in the one try every preparation
passes through (`TryPrepare`), since only it knows them. A value held by a published root
of another entity whose prepared write keeps it, or that has none, refuses the write with
`UniqueConstraintViolation` and the name of the index, of two indexes the one declared
first (`Violation`). The caller receives the attempted primary key in the
declared types, with the supplied spelling. The batch operation number
selects the key of that member. Neither role discloses the other
entity's key. A write that waits for the write that claims or frees its value
([two writes to one entity](#two-writes-to-one-entity)) gives back its root, its handle and
what it reserved first. The prepared writes are looked at only while prepared memory is
held, so in MemoryOnly an ordinary write looks at none; each search is linear in them
(`FindClaimant`, `FindWriteThatFrees`). A write
that does not fit the memory and would take a value held may end refused for memory, since
its root is encoded before the check.

A batch is submitted by `SubmitBatchAsync`, or by `Forward` for a batch a child forwarded.
Its members are prepared by the path of a forwarded write, each root placed from the bytes
the batch of the core encoded when the member was added, or the child sent
(`WriteExecutor.TryPrepareBatch`); its entities are one set (`Entities.BatchEntities`), and
a value it sets or frees is decided as for a single write, over the changes of all its
members. The builder checks and normalizes each primary key once on
addition. Duplicate detection uses the declared comparison of each
part. Submission hashes the normalized keys for the table.

### The waits before the dispatch, and how each ends

- The wait for the lock of the writes is that of a lock: it ends when the holder releases
  it, after work in memory alone.
- The waits in a chain, in the deferred list, in the queue of the prepared writes and in
  steps 1 and 2 of a resolution have no timeout and have the token; each ends when the
  writes it waits for end.
- The wait for another write has no timeout and has the token; it ends when that one write
  completes, which waits for nothing that waits for it; a fault ends it (exception X6).
- The wait for the reads that hold retired memory has no timeout and has the token; a read
  leaves within one step (exception X6).
- On a Durable master a window in which the store answered and did not confirm ends every
  one of these waits but the first, with `Unavailable`, and the write never runs
  ([engine contract](milestone-1-engine-contract.md#diagnostics-backup-and-deployment-boundary)).

### What a write allocates

A write prepared and published in the hold of its call uses the record the coordinator
keeps for the next write (`_spare`), which only the holder of the lock takes and gives back:
no other thread and no registration ever saw it, so it serves again at once, and the call
returns its result as a value. A write that waits keeps a record of its own, allocated then,
with the value source of its task, and the collector takes it once nothing holds its task; a
token that can be cancelled adds its registration. A persistence step that does not complete
at once adds the task of its completion.

A write batch adds, for its call, the array of its members (`BatchMember[]`), which holds
the roots encoded when they were added, and the set of its entities
(`Entities.BatchEntities`), which also names the charge of its input, outside the lock; for
its preparation, once for the batch and used again by each try, the array of its changes
(`PreparedWrite.BatchChanges`); and, when other writes can prepare beside it, its sorted
claims (`Entities.UniqueClaims`).
A waiting batch also has one pair of admission links per member until it leaves
the index. The record releases its inputs and prepared state when the outcome is
decided (`PendingWrite.LetGoOfInputs`). A caller may keep the task and its source
record long after receiving that outcome. An unsubmitted
batch holds its copies until disposal or collection. On submission the builder
keeps neither the operation array nor a replacement set of keys.

The engine tests and the measurement program share `HeldPersistence` in
`Moltaro.Lattice.Measurements/Scenarios/Writes`. Tests can step through the
recorded groups. Measurements disable recording so the fixture keeps no log
during loading and repeated writes.

### When a caller's dispatcher stops

A suspended local write records its outcome in `PendingWrite` before
the runtime asks a captured dispatcher to schedule the continuation.
That request can throw synchronously even with asynchronous
continuations. A dispatcher may already have queued the callback.

Once the outcome is set, keep it and finish the other notifications
and the close scopes. Never schedule a second callback or choose a
replacement context for application code. A stopped dispatcher can
still prevent its own caller from resuming. Failures before settlement
and repeated completion are engine errors.

A dispatcher whose `Post` blocks holds up more than its own caller. The thread that gives
the outcome waits in it, and with it the other outcomes of that thread; on a Durable master
this is the publishing thread, which has left the store by then. While the store does not
confirm, the callers of a told group and the writes refused at the end of a window have
their answers under the turn of the store, because nothing else may be sent before the group
is settled. A dispatcher that blocks there also holds up the settlement, the check of the
leadership and the answers of all others.

### Children

A master publishes every write while children are connected or loading; no write is refused
or delayed because of a child. The capture of a child is registered in a hold of the lock of
the writes (`Children.Capture`), and a write published in a later hold is appended to the
tail of the children in the hold that publishes it, so a write is either published before
the capture starts or delivered after it, whichever hold its preparation was in; the senders
of the children are woken after the hold (`CarryOutDecisions`). A child admits no write
there: it forwards its writes to its master (`Child.Forwarding.Forwarder`).

### Forwarded writes

The receiver of a child's connection submits each write the child forwarded, in the order it
received them, without awaiting one before it submits the next
(`Children.ChildConnection`, `Forward`), so a forwarded write takes its place among the
writes of its entity as any write does. A request received whole is a submitted write and
runs although its child's connection ends. It has no token until it begins to wait for
memory, in a resolution or deferred behind one: then its deadline, half of the time its call
had left, becomes its token (`PendingWrite.ArmDeadline`), and ends it as a token ends a
write made here, with `Unavailable` as its reply. Before it is submitted, a piece of its
request that the budget refused waits on the receiver under the same deadline ([the requests
of a child on the
master](milestone-1-engine-contract.md#the-requests-of-a-child-on-the-master)). It is never
resolved on the thread that submitted it, the receiver of its connection. It brings the root the child
sent instead of values (`ForwardedOrigin`), which the executor places when it prepares the
write. It has no caller: its outcome is its reply, recorded for the child before the write
leaves the barrier of the close, whatever the outcome — a success in the hold that
publishes it, a refusal where its outcome is given, after the hold that decided it
(`GiveOutcome`, `ReturnOwnOutcome`), or at once when it is refused before its admission. Why
the child takes the reply before the transaction, `Delivery.RecordedReplies` says ("The
order that matters"). So once the barrier has drained, every forwarded write admitted has
its reply recorded, or its connection was reset for want of one, and nothing of one runs any
more: no task of it is awaited. When that reset failed too, the write stays registered with its
connection, which then never says that what has no reply did not run. A write
batch a child forwarded is one such write: its members bring their roots, slices of the
request, and it is prepared, waits, is refused and is published as a batch of this master;
its reply says Changed when a member changed an entity.

The receiver registers a complete write or batch with its
[advisory lock](../decisions/advisory-locks.md) endpoint before forwarding
it to the coordinator. Registration and the end of the
connection are ordered together. Releasing input settles an ordinary
attempt after publication or definitive refusal. A retry can stop waiting
and return its input while the original is still active. In that case the
registration also waits for the original outcome. A live release waits only
for earlier unresolved attempts on its connection. If the connection ends
with ownership still outstanding, all its accepted attempts count.

### A fault

A failure of the persistence step or of a publication faults the database, except a store
that answers and does not confirm, which leaves the master Ready
([engine contract](milestone-1-engine-contract.md#diagnostics-backup-and-deployment-boundary)). The coordinator
sets the mark of the fault in the lifecycle word under the lock of the writes
(`FaultGroup`), so writes, reads and the public state see it at once. Reads are refused
from then on, a read that retries on the mark of the publication that failed gives up, and
after the lock the waits for a position are woken and end (`EngineDatabase.Fault`). The
writes of the group published before the failure get their results; the write whose
publication failed and the writes of the group after it get `IndeterminateOutcome`, the
first with the failure as its `InnerException`, and when the persistence step itself
failed the whole group does. Every admitted write still waiting for
dispatch gets `Unavailable`, regardless of cancellation. A faulted
instance refuses subsequent writes and still closes.

A broken retirement reservation or unexpected failure inside automatic
maintenance can also fault an instance. So does a failure that ends the work a
Durable master does for itself, on its store or for its base
(`RunningDurableMaster.StartOwnWork`), since nobody does that work again. A
dispatched group stays inside the close barrier until storage returns. Even on a successful return
the engine refuses publication and reports `IndeterminateOutcome` for
those writes. In that case there is no storage failure to attach.
Confirmed results stand. Undispatched writes get `Unavailable`. When
retirement is uncertain, leave prepared storage to arena disposal at
close. Walking it to return individual reservations could touch a
partly released structure. See
[reclamation and relocation](arena-protocol.md#reclamation-and-relocation).

### What the executor does

A preparation (`WriteExecutor.TryPrepare`) runs in the hold of the lock that checks its
condition. Before it the set has checked the arguments and the core has validated the
entity against the schema, text that is not well-formed and the bound of one value
included.

1. It looks the key up and checks the condition against what it finds: an expected
   revision, then that an insert finds no entity and a replace finds one. What it finds is
   the state every earlier write of the entity left, since no write of that entity is
   prepared and unpublished when a write of it is prepared. A failed condition changes
   nothing. A replace through another spelling of a key compared without case keeps the
   stored one.
2. It prepares what it publishes: an insert takes a new root entry; the values are encoded
   into prepared blocks (`Storage.Roots.RootWriter`), whose slots the writer counts as it
   allocates them, which is the encoded size of the write; then what its publication uses
   is reserved (`Entities.ChangePublisher.TryReserve`): the nodes of the secondary indexes it
   changes, room in the primary index for an insert, which may grow it, and for a replace
   or a delete a place in the retired list, beside what the writes prepared before it and
   not published yet reserved. Before any of it, the values the write sets or moves in
   unique indexes are checked against the published state.

A failure frees all of it. An entity has no size limit of its own; only the memory of the
arena, the memory budget of the database, refuses one or the nodes of its indexes
([write admission](../decisions/write-admission.md), "Configurable root-object size
limit"): then `TryPrepare` returns `RefusedForMemory` with everything freed, and the
coordinator decides what the write waits for before it tries again. A value of a unique
index that a published root of another entity holds ends it as `KeyTaken`, with everything
freed and the index and the root given back to the caller (`Entities.TakenValue`), and the
coordinator decides whether the write is refused or waits.

A write a child forwarded brings the root the child wrote, in the load format, instead of
values (`ForwardedOrigin`). Its preparation places that root as a child places a root of its
load (`Replication.Load.BlockImport`), for the lifetime it goes to; the receiver checked it
as a child checks one, including an exact match of every key part in
the root with the corresponding part of the request
(`Children.ChildConnection`), so the check that placing repeats cannot fail. Its last
mutation is the sequence the write is published at, as for every write. One case writes the
root again from its values. A replace with an equivalent spelling
keeps the original spelling of each String key field, as
`KeepStoredKey` does for a write of values. This rule leaves the
attempted key of a unique refusal intact.

A publication (`Publish`) of the writes of a group, in its order, after the persistence step,
only installs what was prepared, as [above](#how-a-publication-is-made); after each write
`RetiredMemory.AfterWrite` frees what no read can reach any more
([deferred reclamation](arena-protocol.md#deferred-reclamation-16-november-2026)). While a
child or a capture is registered (`Delivery.DeliveryTail.Retains`), each write is encoded for
the children before its stores, from what it publishes — the root it prepared, the key it
deletes, or only its position — and appended to the tail after them, in the order of the
sequences; the senders of the children are woken once the lock is released
(`DeliveryTail.Wake`). The copy is written into the blocks of the tail, under the lock, which
allocates only when the tail takes a block it has no spare for. With no child and no capture
nothing is encoded.

A revision is composed by `RevisionParts` from the history, the root entry's
`LastMutationSequence` and its member mark, which the root entry keeps beside it. The mark is
the number of the member of the batch that made the state (`RevisionParts.MemberNumber`: 0 for
a single write and for a batch of one, from 1 in their order for the members of a larger batch)
XOR the random half of the
[leadership](../decisions/session-consistency.md#a-position-names-its-leadership) that wrote it.
A position changes one entity, or the members of one batch, each with its own number, so the
revision of one entity never satisfies a condition on another, and a recreated entity has a new
one. After a failover that lost commits the next master uses their sequences again, under
another leadership: a revision of a lost state matches the state written in its place by a
chance of 1 in 2^32. `LatticeRevision` is two opaque 64-bit values, so this composition is
internal and can change.

The mark is made by the master that writes the state, for its root entry and for the children,
and again by the recovery of a Durable master, from the leadership and the plain number that the
[journal](milestone-1-engine-contract.md#independent-base-journal-and-recovery) holds
(`RevisionParts.MemberMarkOf`). The write-back of a version into the entity a caller gave makes
it too, on a child as well, from the position of the result. Every other path — the load and the
stream of a child, a saved root, the open of a base — carries the four bytes as they are, so a
state keeps its revision for as long as it lives, whoever leads and whatever the store still
knows of the leaderships. Everything that orders or names members — `OperationIndex`, the
effects of a journal transaction, the check of recovery that their numbers ascend — uses the
plain number. A MemoryOnly master has the leadership 0, and its marks are the numbers.

The condition of a write is an `ExpectedState`: a revision, given to a partial update or
spelled by a `String` version, or an `Int64` version. `WriteExecutor.CheckCondition` compares
it, under the lock of the writes, with the parts of the state the lookup found. No version is
stored: the root keeps the field unset, and a read fills it from the parts of the state it
read. An `Int64` version (`RevisionParts.Int64Version`) puts the low 16 bits of the member
mark into the high 16 bits of the sequence, mixes that with the 64-bit finalizer of MurmurHash3
and multiplies it by an odd number made of the history and the high 16 bits of the mark; both
steps are one-to-one. Its bounds follow, while the history has fewer than 2^48 positions: no
state has the value 0; two states of one leadership, of one entity or of two, have different
values while a batch has fewer than 65,536 members; beyond that, and for two leaderships or two
histories, values are equal only by chance. A `String` version has none of these bounds
but the chance of a lost state above.

## What an application can rely on

- **Order for one entity.** Writes to one entity are executed in the order their calls
  were made: a call made after an earlier call has returned its task is executed after
  it, awaited or not. Calls that race on different threads have no order between them.
- **A write is whole.** Readers see the state before a write or after it, never a
  mixture. So do they each member of a batch, on the master and on a child: no answer
  carries the position of the batch before all of it is visible, and a read that begins
  once its node has reached that position sees all of it. A search or an enumeration that
  runs while the batch is published may return some members as they were before it and
  others as after, as separate reads may.
- **Cancellation is honest.** Before a write is handed to the persistence step, cancelling
  it withdraws it: it did not run and left nothing behind. After that, the call returns
  what really happened.
- **Nothing is refused for being busy.** Writes that arrive faster than they complete
  wait their turn. A write is refused only when it does not fit into the memory of the
  database beside the stored data.
- **Reads are not held up.** A read takes no lock and goes on while writes run.

## What it costs

- **Writes do not speed up with more writing threads.** The work in memory is serial,
  so several threads write about as much in total as one, or somewhat less. Every
  database that keeps one order of writes in memory pays this; what scales with callers
  is the persistence step, through groups.
- **A very large entity holds the others back.** Its values are encoded under the lock,
  so other writes wait for it. Reads do not. Measured: one write of 32 MiB holds the
  lock for about 3 ms.
- **The lock is not fair.** Under many writing threads a single write can wait longer
  than the average. Measured at its worst: beside a caller that writes entities of
  32 MiB one after another, a caller of small writes completed 1,500 to 4,300 a second
  where alone it completes about two million, and a single small write waited up to
  about 110 ms. A write that large gives its processor up once after it releases the
  lock; that helps and bounds nothing. Measured with and without that yield alternated, on
  a machine with other load, beside a caller that writes entities of 32 MiB one after
  another: the p99 of the small writes of another caller was 98 to 115 ms in 12 of 14
  rounds without it and a few µs in the other two, and with it below 18 ms in 10 of 15
  rounds and 24 to 59 ms in the others; the maximum stayed at 110 to 125 ms either way.
  It bounds nothing because a yield gives the processor only to a thread ready on the
  same one, and the lock of .NET lets arriving callers pass a waiting one until that one
  has waited 100 ms. Ordinary writes pay one comparison of their size for it. A gate that
  hands the lock over first in first out was measured and is not used: it bounded the
  wait of a small write behind large ones to one large write, but small writes then went
  no faster than the large ones, and with more threads than processors, 16 writing callers
  beside 16 readers, the writes all but stopped.
- **Measured in memory only**, on the development machine: one calling thread replaces
  about 1.6 million entities a second, 16 threads about 1.0 million in total; reads by
  key on 16 threads beside them stay at about 15 million a second.

## A known design

Nothing here is invented for this database. Publishing one write at a time under one lock
is how established embedded stores execute writes, and gathering the writes that arrive
during a commit into the next commit is the group commit that database servers have used
for decades.

The coordinator follows published designs, taken as ideas and not as code: the single
writer of LMDB, which runs every write under one writer mutex and checks its conditions
against the current state (`libraries/liblmdb/mdb.c`, `mdb_txn_begin` and
`mdb_txn_commit`), and the group commit of the commit pipeline of Pebble (`commit.go`: the
order and the log record under one mutex, publication in order) and of PostgreSQL
(`xlog.c`, `XLogFlush`: whoever finds the log free writes for everyone queued behind it),
with the bounds of the write group of RocksDB (`db/write_thread.cc`).

## Words

The words of the engine, as its code and its comments use them, each with one meaning.

| Word | Meaning |
| --- | --- |
| Position | The place of a write in the one order of the database |
| Prepare | Check the condition of a write and encode its values where no reader sees them yet |
| Group | The prepared writes that one commit of the persistence step takes together |
| Persistence step | Makes a group durable and assigns positions; instant in memory only |
| Publish | Make a prepared write visible to readers and move the position on |
| The lock of the writes | The one lock of a database under which writes are admitted, prepared, handed to the persistence step and published; held for work in memory only, never across I/O or a wait |
| A hold | One time a thread takes the lock of the writes and releases it; what a hold decides for other threads, an outcome or a wake-up, is carried out after it. The verb keeps its plain sense, as in the doubles of the tests that hold something back (`HeldPersistence`, `HeldRead`) |
| The protection of reads | The epochs a read enters and leaves ([how reads are protected](epoch-protection.md)): memory that writes retire while a read is inside is freed only after it has left |
| Storage | The form of the entities in memory: the arena, the roots and their layouts, and the Plain or Dictionary storage of a text |
| Persistence | What makes a write durable: the persistence step of a Durable database, which MemoryOnly completes at once |
| Deferred write | A write admitted while a write the arena refused twice is resolved; it waits, first in first out, until the resolution ends |
| Waiting for a value | A write whose value of a unique index a prepared, unpublished write of another entity takes or gives up; it waits for that one write and is prepared again when it completes |
| Wait for reads | The last step of that resolution: outside every lock it waits for the reads that hold retired memory, then tries once more |
| Capture | What a master gives a child that loads from it: its state at one sequence, copied a root at a time while writes go on |
| Deliver | Send the children that follow a master the transactions after their capture |
| Pass | One enumeration over the entities of a type, a step at a time |
| Switch | A hook of the tests that runs an action once at one place of the engine, so that a test knows a step has been reached: the read switch inside a read by key, the growth switch in the growth of a primary index, the wait switch at the first wait of such a resolution; armed by `ArmReadSwitch`, `ArmGrowthSwitch` and `ArmWaitSwitch` |
