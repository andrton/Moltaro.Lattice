# Session consistency through applied positions

**Accepted on 14 November 2026.** A write forwarded through a child succeeds only
after master completion and coherent application on that calling child. Related
requests carry a minimum applied position and wait for it, with a finite timeout,
on whichever node serves them. Do not wait for all replicas. Sticky routing is not
required for correctness.

This extends Q08.1.2/Q08.1.3. Ordinary reads without a minimum position retain their
accepted local-state semantics, including during disconnection. The master's Durable
completion remains PostgreSQL commit plus coherent arena/index publication.
It does not add external dependencies, quorum voting, historical snapshots or a
PostgreSQL connection on children. This is a design contract, not implemented SDK
behavior or a completed replication test.

<a id="no-session-object-amended-on-18-december-2026"></a>

## No session object — amended on 18 December 2026

The owner decided on 15 December 2026 to remove the session from the public contract. On
18 December 2026 the contract of [S33F part 5](../work/epic-1/sprints/s33f.md#contract-of-part-5)
was written and he approved it. The guarantee stays the same; only its form changes.

- **One wait per request.** The application carries one position between related
  requests, the `Position` of its last write. It waits for that position once on the
  serving node with `WaitForPositionAsync` and then uses ordinary synchronous reads and
  writes. No read or write takes a position or a session. The asynchronous reads that
  existed only to wait are removed, and so are the result types that carried a read
  position.
- **What the wait guarantees.** After a successful wait, the reads on that node see the
  position or a later one. A reload or a change of history between the wait and a read may
  not give that read older or unrelated data as current. The checks of the last section still
  apply to this form.
- **How a child keeps this.** After a lost connection a child goes on from its position, so
  it never goes back. A reload replaces all of its data at once, and a read that begins meanwhile
  waits for the new data or fails. Within one leadership a child refuses a load that ends below the
  last position it has shown. A child whose master lost writes in a failover can go back:
  waiting for the position of such a write then fails with `HistoryMismatch`, as every wait for
  a position of another history does. A wait that is running when the reload begins goes on over it,
  within its own time, and is decided by the history of the new load
  ([engine contract](../design/milestone-1-engine-contract.md#loading-again)).
- **Writes carry no dependency.** The master is never behind a position it issued, so a
  write through a child needs none. A write through a child still succeeds only once that
  child has applied it.
- **Repeat.** A repeat names the operation ID it repeats as an argument of the write. It
  shares nothing with other writes.

The [facade handoff](#facade-handoff) below describes the session form that this replaces:
points 1, 5 and 6 and the paragraph on streaming no longer apply. The meaning of a position,
the explicit wait and the three separate identities are unchanged.

## Meaning of a position

A token identifies **one database history and a complete published transaction
position**. It is a logical ordering value, not a wall-clock timestamp, object
revision, permanent snapshot identifier or an exact count of elapsed changes.
A later applied prefix includes the earlier prefix; the result may contain later
committed values, deletions or recreations. A multi-object query still has the
accepted live-traversal semantics, not a shared snapshot.

**Amended on 21 December 2026:** a position also [names its leadership](#a-position-names-its-leadership).

Positions are comparable only within the same history. Ordinary Durable reopen
preserves history; restore/new history follows the existing reset contract. A token
from another history must fail explicitly, not be compared numerically or silently
discarded. The client should carry an opaque typed value or its wire encoding; a
bare number without history identity is insufficient across restarts/restores.

For example, a request requiring position 120 waits until the local coherent applied
prefix is at least 120. New writes 121 and 122 do not change that fixed target.
A disconnected node already at 120 can satisfy the request locally; one at 117
cannot return stale data as success. An unbounded wait is not permitted.

## A position names its leadership

**Decided by the owner on 21 December 2026.** An asynchronous standby of the store can
take over without the last commits. The next master continues the same history and writes
other data under the sequences of the lost commits. With a history and a sequence alone, a
position the application kept from a lost commit would look reached, and a wait for it
would end on data its caller never saw. So a position also names the leadership that wrote
it. Each open of a Durable store begins one.

A node knows the leaderships that wrote something, each with its start, the sequence after
which it wrote. A leadership ends where the next one starts. A master has them from its
store, and a child gets them from its master when it connects. Every wait goes by one rule:

| The leadership of the position | A wait on a master | A wait on a child |
| --- | --- | --- |
| Known, and it ended at the position or after it | Done once applied | Done once applied |
| Known, and it ended before the position | `HistoryMismatch` at once | `HistoryMismatch` at once |
| Not known | `HistoryMismatch` at once | Not done: `SynchronizationTimeout` at the deadline of the wait, unless the child learns the leadership first and the wait is decided again |

- **The end belongs.** The last sequence the standby received is one the next master holds
  as well, so positions from before the loss stay valid.
- **A child may be behind** the master that gave the position, so it does not refuse a
  leadership it does not know. It does not take the position for one it applied either.
- **The loss of the master ends no wait on a child.** The child connects again by itself and
  may be back in time, so a wait ends by its own deadline and not at the loss. A child that
  comes back takes the leaderships of the master it comes back to, and every wait that still
  runs is decided again by this table.

  **Amended on 25 December 2026:** until then a wait on a child ended in
  `SynchronizationTimeout` once the child had lost its master. That was right while a child
  did not come back by itself. Now that it does, the loss says nothing about the position.
- **The same position again.** A repeat of a write and a lookup of its outcome report the
  position of the original, also under a later leadership.
- **The bound.** A store remembers the last 1,000 leaderships that wrote something, the
  current one among them before it writes. A position of an older one is refused as one
  whose leadership is not known, though its write was not lost. A repeat of that write, or
  a lookup of its outcome, gives a position without its leadership instead, and a wait for
  that one is done on the node that gave it and on the children that follow it.
- **The text.** A position is written with all the digits of its numbers, always 50
  characters, and only a text of that length is read back. One that lost its last digits, in
  a column too short for it, would name an earlier position, and a wait for that one would
  end too soon.
- **MemoryOnly.** Each open begins a new history, so nothing is lost within one, and its
  positions name no leadership.

A leadership is a number that advances at each open. That alone would not tell two of them
apart: a standby that lost the last open would give the same number again. Half of the
number is therefore random ([how a write is executed](../design/write-path.md#the-leadership-of-a-position)).
Two leaderships that take the same place in the order have the same number by 1 in 2^32.

This names a lost commit and does not bring it back. A standby that may be promoted is
still to be [replicated synchronously](../guide/hosting.md).

The question asked of a position, whether its leadership ended before it, is the one of the
terms of Raft and of the leader epochs of Kafka. PostgreSQL keeps where each of its
timelines began and does not make their names unique; Redis draws the name of a replication
history at random.

## Facade handoff

Names below describe responsibility and are illustrative; final signatures and wire
encoding remain with the facade implementation. Keep generated/typed and dynamic
access equivalent.

1. Provide a common request consistency context with `MinPosition` and a finite
   synchronization deadline/budget, plus cancellation. Support it for ID reads,
   absence checks, enumeration/query, protected access and writes, including whole
   WriteBatch. It is a required capability of the facade, not a mandatory non-null
   argument at every call site.

   **Amended on 18 December 2026:** there is no session object; see
   [session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
   No read or write takes a consistency context: the application passes the `Position`
   of its last write to `WaitForPositionAsync` once, and the calls after it take none.

2. Use `MinPosition = null` to request ordinary local reads without an additional
   freshness constraint. Do not use -1 or a bare zero as an absence sentinel. Position
   zero with a valid history identifies an initial prefix; a default/invalid token
   must not masquerade as a valid history. A supplied constraint is never ignored.

   **Amended on 18 December 2026:** there is no session object; see
   [session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
   No read takes a `MinPosition`, so every read is an ordinary local read; the position
   the application supplies is the `Position` of its last write, passed to
   `WaitForPositionAsync`.

3. A constrained read waits **before** evaluating or exposing data, outside arena,
   object and index protection. Use asynchronous entry points or an explicit
   asynchronous request-context admission step; do not hide potentially long network
   waits in the synchronous protected-view callback. Capture the target once.

   **Amended on 18 December 2026:** there is no session object; see
   [session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
   The wait before the reads is the application's one call to `WaitForPositionAsync`
   with the `Position` of its last write; a read itself never waits for a position.

4. A write carries the dependency to the authoritative master and is ordered after
   that history/prefix before its state-dependent execution. It does not require
   refreshing the receiving child's whole arena before merely forwarding a command.
   Success through a child requires local application through both the dependency
   and the committed operation, without waiting for unrelated replicas.

   **Amended on 18 December 2026:** there is no session object; see
   [session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
   A write carries no dependency, because the master is never behind a position it
   issued; a write through a child still succeeds only once that child has applied it.

5. Successful data-operation results expose an observed/applied token, including
   not-found, empty results and successful no-op outcomes. Write results identify
   their operation boundary as needed for result recovery; the session watermark
   must also cover any newer incoming dependency. A replayed old operation receipt
   must not move a session backwards.

   **Amended on 18 December 2026:** there is no session object; see
   [session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
   A read returns no position; the `Position` of a write is the one position the
   application carries to its next request.

6. Advance session context monotonically: merge returned and existing positions
   using the greater position **within the same history**, including when concurrent
   responses arrive out of order. Export that context to the next related request
   regardless of which pod receives it. No external session database is required.

   **Amended on 18 December 2026:** there is no session object; see
   [session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
   There is no context to merge: the application keeps the `Position` of its last write
   and passes it to `WaitForPositionAsync` on the node that serves its next request.

7. Return an explicit timeout/history-mismatch outcome when the constraint cannot
   be satisfied. No stale-success fallback is implied. After a write commits on the
   master, a timeout waiting for the child does **not** roll the write back. Preserve
   its operation ID and the accepted result-resolution/safe-retry semantics.

For live enumeration/query, response metadata must cover the complete published
effects actually exposed, not merely an unsynchronized position sampled before
later rows were read. Streaming must carry/update context as results are exposed,
including a final context for an empty result. It must not claim all returned rows
belong to one snapshot. Exact result wrappers/context ownership are implementation
work; the request context must not be global mutable state shared by unrelated users.

**Amended on 18 December 2026:** there is no session object; see
[session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
An enumeration or a search reports no position: the application waits once with
`WaitForPositionAsync` before it, and what it returns is at that position or later.

Keep three identities distinct:

| Identity | Purpose |
| --- | --- |
| Consistency position | Minimum applied database history/prefix for dependent operations |
| Entity revision (`LatticeRevision` in the facade) | Detect a concurrent change to one object |
| Operation ID | Resolve a submitted write and prevent duplicate application on retry |

Waiting for a position does not prevent another writer from changing a record after
it was read. Use the separate accepted revision precondition for that protection.
Receipts and position tokens also have different lifetimes: removing old journal
payload does not invalidate a position that a compatible replica has already passed.

## Explicit local position wait

**Facade clarification accepted on 14 November 2026:** provide a separate asynchronous
wait for a supplied position, declared in the public contract as `WaitForPositionAsync`. An application
can admit a request by waiting once, then perform local ID/index reads using the same
request consistency context. This exposes the existing minimum-position mechanism;
it does not introduce another synchronization protocol or change write completion.

**Amended on 18 December 2026:** there is no session object; see
[session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
The reads after the wait take no context: they are ordinary local reads.

- Capture a valid history/position target once. Complete only when this instance is
  ready and its coherently applied prefix covers that target, including all affected
  data, primary/secondary indexes and the complete WriteBatch. Receiving bytes,
  committing on the master or advancing the saved PostgreSQL base is not sufficient.
- If already satisfied, complete from local state without a master round trip. If
  behind, asynchronously wait for ordinary ordered application with a finite deadline
  and cancellation, outside arena/object/index protection. Do not chase new master
  positions or wait for other replicas. This call does not fetch just one object or
  independently mutate a child.
- A timeout, cancellation or incompatible history is explicit; none establishes
  permission to return a stale result as success. Cancellation ends this wait, not
  replication or a previously committed write. Waiter state remains bounded under the
  existing resource policy; exact defaults and implementation remain engineering work.
- Success establishes a lower bound, not exact equality with the master's current
  state. Later changes may already be visible. It does not hold a lock, freeze data,
  retain an old version or create a snapshot across subsequent reads.
- Preserve `MinPosition` in the following operations' request context/options. At
  access admission, revalidate current readiness, history and applied progress under
  lifecycle coordination. A previous successful wait does not pin an arena: reload,
  close/reopen or history change between wait and read must cause bounded re-waiting
  or an explicit failure where appropriate, never an unconstrained stale read. Within
  one uninterrupted ready lifecycle, the already-satisfied check adds no new wait.

  **Amended on 18 December 2026:** there is no session object; see
  [session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
  The following reads take no `MinPosition`; after a wait with the `Position` of the last
  write, a reload or a change of history before a read still may not give that read older
  or unrelated data as current. How a child keeps this is said there too.

For example, the host receives a token covering position 120, waits locally through
120, then searches `Users.ByEmail`. It may find the value from 120 or a later committed
value, including later deletion; it must not query an index that is still at 117.
An explicit wait is useful before several operations. Passing `MinPosition` directly
to an individual indexed operation provides the same admission guarantee without
requiring a separate call. Typed and dynamic access share these rules.

**Amended on 18 December 2026:** there is no session object; see
[session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
No operation takes a position: the wait with `WaitForPositionAsync` before the search is
the only form of this admission.

## Costs and implementation boundary

An already-satisfied read needs a local history/position check; a lagging read waits
for replication. A child-facing write additionally waits for that child's application,
not the slowest child in the deployment. Retained state is a small request/session
token and bounded waiter bookkeeping, not another arena or historical data versions.
Exact wait/count/memory defaults remain Q14/Q08.1.3 measurement work.

**Amended on 18 December 2026:** there is no session object; see
[session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
The state an application retains is the `Position` of its last write; there is no session
token.

The existing ordered stream, complete-WriteBatch application and applied-prefix
tracking provide the foundation. Verify delayed/out-of-order responses, a pending
earlier batch, multiple receiving pods, timeout after durable commit, safe retry,
disconnection, empty results, explicit wait followed by index access, and reload or
history change between wait and access before implementing the guarantee
as production behavior. These checks are not performed by the storage prototypes.

## Established pattern

This is read-your-writes/session consistency using a propagated dependency token.
[Azure Cosmos DB documents carrying session tokens between web nodes](https://learn.microsoft.com/en-us/azure/cosmos-db/how-to-manage-consistency#utilize-session-tokens),
and [MongoDB documents causal sessions across members](https://www.mongodb.com/docs/manual/core/read-isolation-consistency-recency/#causal-consistency)
under its read/write-concern requirements. These are examples of the approach, not
dependencies or a claim that Lattice implements those products' complete guarantees.
With one authoritative master and an ordered database stream, Lattice uses one
history-scoped position rather than introducing multi-master vector clocks.

**Amended on 18 December 2026:** there is no session object; see
[session-consistency.md#no-session-object-amended-on-18-december-2026](#no-session-object-amended-on-18-december-2026).
The dependency token the application propagates is the `Position` of its last write,
which it passes to `WaitForPositionAsync` on the node that serves the next request.
