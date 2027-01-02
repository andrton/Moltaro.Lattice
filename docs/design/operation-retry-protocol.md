# Operation admission, results and safe retry

Implementation baseline for milestone 1, 14 November 2026. This completes the
mechanism behind the accepted [operation contract](../decisions/mutation-commands.md#operation-identity-and-retained-results-accepted-for-v1).
The [bounded PostgreSQL experiment](../../src/Prototypes/OperationRetry/README.md) checks
the state transitions; it is not the production writer or a throughput claim.

## Identity and ownership

The SDK automatically assigns an immutable operation token **before submission**:
database history, master-issued admission generation, and a random operation UUID.
The master supplies the current generation during connection/open and refreshes it
as it rotates. The master controls admission. A token
never changes generation on retry. WriteBatch has one token for the whole batch.
Independent writes in an internal group commit have separate tokens.

The operation fingerprint is SHA-256 over the versioned canonical request encoding:
schema version, operation kinds, type/key identities, ordered commands, all supplied
values and revision conditions. Preserve text spelling, numeric representation and
collection command order. Bind database/history in the enclosing token. Map/Set bulk
input is normalized once under its accepted validation rules before encoding. A
caller keeps the original inputs needed to reproduce that encoding for
resubmission. Status lookup needs only the token. Reusing the token
with a different request gives `OperationConflict`.

For a type containing composite references, a save or update includes
the count and supplied integer types of reference parts after the key.
Traverse the fields and operands in encoding order, including nested
values. Only the normalized reference values enter storage. A matching
reference lookup can therefore use a different integer width while a
repeat must preserve the supplied width.

Local reads never consult the operation table. In Durable mode,
PostgreSQL owns retained rows and the master keeps only active
coordination state in memory.

## MemoryOnly

One master owns admission and the outcome of every write in its history.
The SDK obtains a generation at open and receives updates on the child
stream. There is no per-write ID request. An application can save the ID
before sending through `OperationSubmitting`. The ID is also available
with a successful result or an indeterminate error. A new call made with
the same arguments alone gets a new ID.

`GetOperationStatusAsync` consults the master. After a lost reply,
resubmit only the original command, with the original ID as its
`repeatOf`, if the application decides to retry. The repeat returns the
original result at the original position; on a child it completes once
the child has applied that position. A query of status alone does not
prove local application.
For a child lookup the master queues just the ID. It observes the outcome
when preparing the reply so queued lookups do not accumulate copies of
command results. Only semantic refusals can establish a rejected outcome.
Rebuild a submitted update or batch for replay. Command results belong
to that submission. Preserve their original changed bits.

The master issues a generation every 60 seconds. A new ID may first
enter in its generation or the next, covering refresh in flight; the
generation closes for new work at the second boundary. An ID without a
receipt is still admitted until the retention window of its generation,
counted from the start of that generation, ends: every receipt of that
generation expires no earlier, so until then an absent receipt proves
that the ID never committed. The rule is the same on a MemoryOnly and a
Durable master and for a write through a child. It is checked against
the saved nondecreasing clock floor, and a refusal saves its floor
first, so a clock set back cannot admit the ID again. From its admission
until its outcome an ID has one attempt: a repeat joins it, and its
status is `Pending` on a MemoryOnly master and `Unknown` on a Durable
one, however long it waits. Its receipt expires the retention window of
its generation after its admission. A write through a child is admitted
within its deadline while the child's `SlowPeerTimeout`, the master's and
two generations together stay within the master's `OperationRetention`;
a write that reaches the master after the window of its generation is
refused as expired and never executed. A child that loads takes the
generation of its LoadEnd and learns of later ones once it follows, so
after a build of its indexes of about the window its first writes are
refused in that way until it has caught up. So are those a child sends around the
moment at which a store that confirmed nothing for about the window confirms
again. A window change closes earlier
generations for new work; each generation keeps the window it began
with. Keep evidence through generation
close and settlement even for a shorter retention window. Use a
nondecreasing UTC floor for expiry and elapsed time for wait deadlines.

Receipt storage counts against the instance budget once a receipt has its
place. A fresh write whose place needs a page the budget refuses is admitted
and takes its place at its first try, through the resolution of a refused write
([write path](write-path.md#the-refusal)); until then its receipt is part of
that waiting write, like its other bookkeeping, and the number of such
receipts is the number of writes waiting. A repeat joins it; if it ends
without a place, it leaves no receipt. Keep space for
single-delete receipts separate from temporary delete workspace. At
saturation a fresh direct delete waits for space before taking an ID.
A repeat looks up the existing entry before paying for another.
`OperationAdmissionTimeout` bounds waiting for room to start a durable
write, waiting for a receipt or joining an active attempt. A timeout before execution reports `Unavailable` for
that attempt. A join that times out reports `IndeterminateOutcome`
and leaves the original running. A withdrawn attempt never runs in
the background. An admitted transient refusal remains bound to its
request for explicit resubmission within the window, once its receipt has
its place. A write that ends before its receipt has its place is not bound
to its operation ID, like a refusal before admission: a refusal for memory
after the resolution, a cancellation or a deadline. Its ID is then Unknown,
and a repeat joined while it waited gets its outcome. A terminal refusal
is replayed without checking the state of the data again.

Closing the MemoryOnly master ends the history and its receipts.
A Durable master restores its history and receipts when reopened.
Recovery on a live instance is planned.

## Persistent metadata

Provider tables belong to the opened database. SQL types below describe values;
names are internal and are not public SDK signatures.

| Owner | Required fields / constraints |
| --- | --- |
| Database control | Database ID, history, current generation, retired-generation high-water mark, authoritative clock floor, committed position, count of commits |
| Admission generation | Monotonic Int64 ID, admission-close time, configured window captured at creation, maximum promised expiry |
| Operation receipt | Unique `(generation, operation UUID)`; fingerprint; first-admitted UTC; expiry UTC; Committed/Rejected state; compact outcome; committed position for a success |
| Mutation journal | Whole transaction boundary, position, versioned effects and integrity information; independent of receipt cleanup |
| Leadership | A monotonic leadership number in a row of its own; advanced by a master when it takes the store, read under a shared lock by every transaction that changes the store. The last 1,000 leaderships that wrote something, the current one among them, each with the position after which it wrote, in a table of their own |

There is no durable Admitted or Executing state. Until the transaction of its group
commits, an operation exists only as an active attempt in the master's memory. That
transaction records the admission and the terminal state together, so no stored row
can describe an operation whose effects might still follow. Committed and Rejected are
durable terminal states within retention. Rejected stores a compact stable error code
and relevant member/field identity. Do not retain request bodies or old document
copies in receipts.

<a id="one-durable-transition"></a>

## One durable transition

The [decision of 14 December 2026](../decisions/checkpoint-and-journal.md#one-root-image-and-a-checkpoint-from-the-arena)
replaced the earlier separate admission transaction.

1. Validate token/history, structural input and capacity. Under operation coordination
   the ID becomes one active attempt in the master's memory. A write made on the master
   takes its new ID only once it has its place, and `OperationSubmitting` runs after the
   attempt is registered and before the write can start; a write refused before its place
   has no ID. A retry or a forwarded
   request first looks up its receipt, in one query with all that wait for the same turn of
   the store, and replays a Committed or Rejected one without
   executing. Otherwise the ID must still be admissible: its generation is open, or the
   retention window from the start of its generation has not ended. Nothing is
   written yet.
2. Prepare the accepted mutation, reserve publication capacity and recheck current
   existence/revision conditions through the ordered writer. Prepared operations form
   a commit group. At the handoff recheck cancellation. An admitted attempt never expires
   before its outcome: the admission state the group commits keeps the range of its
   generation while it is active.
3. In one PostgreSQL transaction, sent with its COMMIT in one round trip: check
   leadership and the committed position, replace the admission state, insert one
   receipt per operation and append the journal entry of each success. The receipt
   holds the fingerprint, `FirstAdmitted`, `Expires = FirstAdmitted + the window its generation began with`
   and the terminal state. A success is Committed with its result and position, even
   a no-op. A definitive semantic refusal is Rejected with its error, without a data
   effect or a position. The same admission state extends each generation's maximum
   promised expiry.
4. Await commit, then coherently publish arena/index changes in position order. A
   master call succeeds only after publication. A child call also waits for its local
   applied prefix through that position. Lookup of a Committed receipt alone is not
   ordinary Save success. After publication failure, serving stops until reopen.

A transient resource or storage failure commits nothing for its operation: no receipt,
no promise, no effect. The operation was never durably admitted, so its retry window
has not started. A repeat is a new first admission and executes once if it arrives
before the retention window from the start of its generation ends; after that it is
Expired. MemoryOnly, which has no
transaction, instead keeps such a request bound in memory for the whole window.

The receipt is the durable admission. Because the transaction is atomic, a receipt
exists exactly when its group committed. A rolled-back group leaves no binding that
would have to be resumed, and a committed one has its deadline and request binding
already recorded. A lost reply is resolved by the presence of the receipt (see
[Repeat and status behavior](#repeat-and-status-behavior)).

The operations of a group share one transaction and one WAL flush; no SQL call per
operation or batch member is required. The master never waits to fill a group, so
the grouping delay is bounded by the write latency budget. Generation rotation before
an ID is issued and a clock-floor advance before an expiry is reported are the same
transaction with no operations.

SQL transitions use the same short provider-control ordering as the authoritative
commit stage: database control -> generation -> receipt. Acquisition and retirement
cannot race around a missing row. Unique constraints enforce identity; an existing
receipt for an ID makes the whole group fail, so the transaction never replaces one.
Every check that would refuse the group raises an error inside the transaction, so
the COMMIT already sent in the same round trip rolls it back. PostgreSQL documents
[row locks](https://www.postgresql.org/docs/18/explicit-locking.html#LOCKING-ROWS),
[conflicting inserts](https://www.postgresql.org/docs/18/sql-insert.html#SQL-ON-CONFLICT)
and that an error in a [pipeline](https://www.postgresql.org/docs/18/protocol-flow.html#PROTOCOL-FLOW-PIPELINING)
skips the following commands of the transaction.
These are SQL locks, not arena/root locks; readers retain local access during I/O.

## Repeat and status behavior

| Authoritative state | Same-token submission / status |
| --- | --- |
| Active matching attempt | Join bounded coordination or return Unknown on timeout; never run another mutation concurrently. Status is Unknown until its group commits. Unavailable when the attempt is withdrawn before dispatch (below) |
| Active attempt, different request | Wait within the admission deadline for the attempt to finish, then resolve against the receipt; never run both |
| Committed, unexpired | Return the original compact result/position; satisfy publication and calling-child application before ordinary write success |
| Rejected, unexpired | Return the stored rejection; do not re-evaluate against newer objects |
| Existing token, different fingerprint | OperationConflict, no execution |
| No visible receipt | Unknown; not proof of rollback while a commit of that ID might be in flight. A repeat executes it once as a new first admission until the retention window from the start of its generation ends |
| No receipt after the retention window from the start of its generation | Expired; refuse new admission and do not silently obtain a new token |
| Expired receipt or retired generation | Expired/Unknown, no new effects; application reconciliation is required |
| Different history | HistoryMismatch; never execute against the restored/replacement history |

### A repeat of a withdrawn attempt

A caller's cancellation belongs to that caller. An attempt whose token is cancelled before
its dispatch is withdrawn: its call ends in `OperationCanceledException`, which means that
this call was withdrawn and nothing was executed. It is not a promise about the ID: a
later repeat of the ID can still execute the write. A repeat that joined the withdrawn
attempt is never reported as cancelled because of that token. It ends with `Unavailable`:
the attempt it joined was withdrawn before dispatch, nothing was executed, repeat it. The
application repeats the write with the same ID, and that repeat executes it at most once.
The rule is the same on a MemoryOnly and a Durable master and through a child.

A join does not take the withdrawn attempt over. A direct single write keeps no operands
while it joins, since nothing charges them to the budget, so it has nothing to execute; one
answer on every path keeps every join free of a reservation. An attempt dispatched before
the cancellation is not withdrawn, and its callers get its real outcome.

A commit whose reply is lost is settled by the master itself while it can: it takes its
leadership back, and only once no transaction of an earlier connection can still commit
does it read the receipt of the group's first operation. Present means the group
committed and is published; absent means it rolled back, and the same group is sent
again. When the leadership is not back within the storage recovery wait, or another
master has taken the store, the commit reports `IndeterminateOutcome` and faults the
master. Nothing more can commit through that leadership: the provider ends the session,
and a new master takes the store only after it ended. After reopen the receipt alone
decides, as above.

A store that answered within that wait and does not confirm, as while a synchronous
standby is away, leaves the master Ready
([engine contract](milestone-1-engine-contract.md#diagnostics-backup-and-deployment-boundary)). The commit reports `IndeterminateOutcome` once,
and from then on the master never sends the group again, since its callers may have
submitted the writes under new IDs. Until the store confirms, the outcome of these IDs is
open: status answers `Unknown`, and a repeat joins the attempt and waits, at most
`OperationAdmissionTimeout`. Then the receipt decides. Present: the group is published and
the repeat returns its outcome. Absent: the repeat ends with `Unavailable`, and the ID can
be sent again. A repeat that found no attempt to join and whose receipt cannot be looked up
ends with `Unavailable` too: the earlier call may have run, so the same ID is to be sent
again. None of this extends the retention of an ID, which counts from its admission: after
a longer absence it is expired, whether the write committed or not.

A definite failure is known at once to have committed nothing, and
the master stays Ready ([engine contract](milestone-1-engine-contract.md#diagnostics-backup-and-deployment-boundary)).

Status waits only within configured deadlines and returns explicit uncertainty on
storage failure. It never reports absent/empty success for an unavailable store.
Retries do not extend validity or automatically refresh tokens. There is no automatic
SDK transport retry policy in milestone 1.

## Expiry, cleanup and crash ordering

Use 60-second admission generations as an initial internal setting. The retry
window is the accepted configurable **15 minutes from first admission**, not from
generation creation. In Durable mode first admission is the preparation of the group
that holds the operation, before its commit, so a slow commit uses part of the
window. Closing a generation refuses IDs the
master would issue now. An ID of it without a receipt is still admitted once until
the window from the start of the generation ends, so a write that never committed
keeps the whole window; retained unexpired operations remain resolvable. New
configuration applies to new generations; it cannot shorten old receipts.

The admission state a group commits keeps the range of the generation of every active
attempt, so an attempt admitted within its window commits its receipt however long it
waited. A transaction dispatched before a deadline may
finish afterward within engine failure deadlines. Cleanup must wait for it, and its
original caller may receive the actual result. Expiry cannot cancel a possibly
committed transaction. A repeat that finds a receipt never starts effects: it replays
the stored outcome while the receipt is unexpired and reports Expired afterwards,
even when the old receipt is still physically present.

Retire generations in order. Under the same provider ordering, verify that admission
is closed, the window from its start and every promised expiry have passed, and any
SQL transition has settled.
Advance the durable retired-generation boundary **before or atomically with** receipt
deletion. Production cleanup deletes rows in bounded batches after that boundary is
durable; a crash between marking and deletion only retains excess rows. The experiment
performs both in one tiny transaction. Missing generation rows at/below the boundary
always mean retired, never a new operation. Do not retain a tombstone per UUID forever.

As built (`Engine/Writes/AdmissionState.cs`, `DurableStore`, whose file `DurableStore.OwnWork.cs` holds the
master's own work):

- The admission state keeps the consecutive generations of one retention as one range:
  each starts one generation duration after the one before, and the range keeps the
  largest promise any of them gave, counted from the start of the generation. A commit
  therefore writes a state that does not grow with the generations of one retention.
  A generation leaves its range, from the front, once it no longer admits and its window
  and that promise have passed; every generation below the first range is expired.
- The master's own work on its store has three parts, each on its own so that none holds
  up another: the check of the leadership at every `LeadershipCheckInterval`, the
  rotation and the retirement.
- The master rotates a generation as its own work when it is due, one generation
  duration after its start, whatever `LeadershipCheckInterval` is, and a write rotates
  one before it issues an ID. A rotation that does not commit is tried again a
  generation duration later. If the store answered and did not confirm, it is tried as
  soon as the store confirms again
  ([engine contract](milestone-1-engine-contract.md#diagnostics-backup-and-deployment-boundary)).
  The children are told of a new generation at once. The delivery to a child and its load
  read only the generation confirmed last, so a store that is away or refuses the advance never holds
  up a heartbeat, and an idle child holds a generation the master still admits.
  A MemoryOnly master has no store: a maintenance turn, every 16 ms, and each write
  advance a due generation whenever the writes lock is free, and so does a sender at
  its wake, at least once a generation duration. A sender that finds the lock held
  sends the generation advanced last and tries again a second later, so a write never
  holds up a heartbeat.
- Once a generation duration the retirement retires the generations below the first
  range. In the turn of the store it commits the admission state with the new retired
  boundary, a commit of its own, and only then removes their receipts with
  `ILatticePersistenceSession.RemoveReceiptsAsync`, 1,000 at a time, each call in a turn
  of its own so that the writes go on between them. It goes on until none is left,
  however long that takes: a group of writes adds at most 32 receipts in its turn, so
  the removal keeps up with sustained writes. A commit whose outcome is unknown
  is settled within its turn, so no removal runs while it is unsettled.
- Which generations still have receipts to remove is kept in memory, apart from the
  admission state and the retention of the journal: after an open the first retirement
  removes through the retired boundary, which is what a crash between the mark and the
  removal left behind.
- The PostgreSQL provider stores the generation of each receipt with an index on it,
  and removes at most the limit given in one statement that takes the shared lock of the
  leadership first. Its control row counts the commits, so that the check of the
  leadership also finds a lost commit that changed only the admission state.

Authoritative time comes from the master/provider UTC clock with a persisted
nondecreasing floor. Backward adjustment delays expiry; it must not revive expired
tokens. Within a process, monotonic elapsed time drives waiting. Operational UTC
correction forward can expire a wall-clock deadline sooner; this is not a guarantee
against arbitrary changes to the host clock. Test time is injected only in the
prototype; clients cannot submit it.

On ordinary reopen, finish/reconcile old SQL activity before serving; restore the
same history, clock floor, generations and receipts. Active attempts do not survive
a restart; their operations committed nothing unless a receipt exists. Committed
operations replay from the data journal as usual. Receipt retention is independent
of saved-base advancement/log removal.

Restore from backup creates new history before serving, so pre-restore tokens cannot
execute. MemoryOnly uses the same state machine in bounded process memory and a new
history after restart; it makes no cross-restart result-recovery promise. The [retained results decision](../decisions/mutation-commands.md#operation-identity-and-retained-results-accepted-for-v1)
puts these results in the instance budget with no separate MemoryOnly limit.
A separate Durable receipt budget is planned. Preserve all
unexpired results. The [single-delete guarantee](../decisions/write-admission.md)
also applies when memory is full. See [MemoryOnly](#memoryonly) for receipt admission.

## Capacity and failure invariants

- Account for receipts, indexes and cleanup backlog in the durable receipt budget when set.
  Check capacity before admission and never evict unexpired receipts.
- Account separately for active coordination and retained input/preparation bytes.
  Failed admission releases reservations and changes no data.
- Once the transaction of a group is dispatched, accepted engine-owned
  completion/uncertainty rules apply. Caller cancellation cannot change its outcome.
- No-op results also receive receipts. Repeating an already-absent Delete cannot
  delete a later insertion. Successful no-ops advance the operation stream position;
  confirmed unchanged roots keep their revisions. Full Save does not perform an
  equality diff and remains a new mutation even if supplied values happen to match.
- The original receipt's position is used on retry, not a new position. WriteBatch
  commits and publishes whole; the protocol never acknowledges its members separately.

## Evidence and remaining implementation work

The bounded experiment checked the earlier form with two durable transitions,
duplicates, fingerprints, no-ops, rollback, expiry, configuration changes, retirement
races and actual worker exit before/after commit. The shared provider suite and the
engine's durable tests check the single transaction. PostgreSQL service/power loss,
transport cancellation, full arena publication, group commit throughput and SDK
integration are release verification work. Earlier WriteBatch experiments cover separate arena/publication
and saved-unit failure boundaries. These results do not replace integrated tests.

This protocol is selected for the first implementation. Its correctness does not
depend on a particular generation duration, SQL batch size or guessed throughput.
Performance gates remain those in [performance requirements](performance-requirements.md).
