# Named advisory locks

**Q59 · 15 December 2026 · Agreed for S34A**

The [sprint brief](../work/epic-1/sprints/s34a.md) gives the signatures, timeout
policy and acceptance cases. The [S34 handoff](../work/epic-1/sprints/s34a-handoff.md)
covers integration with reconnect and reload. [Acquisition](../guide/advisory-locks.md)
works on the master and on connected children. A child connects again by itself and takes
no lock with it.

## Problem and scope

A department and its schedule can be independent entities. An application may
need to read both while another process edits them. A reader takes a shared
lock on `department:42` before the first read. Every cooperating writer takes
an exclusive lock on that same name before reading or changing the data and
awaits its writes before release. Both may use different children of one master.

The application defines the relationship between names and data. Unrelated code
can still read or write any entity. A lock neither freezes replication nor creates
a snapshot. Use a write batch for atomic publication of multiple changes. A
failure halfway through separate writes can leave earlier writes visible.
A version check on an entity addresses stale edits made before acquisition.

**Scope of the amendment.** Add named advisory locks to v1 as a narrow
exception to the [deferral of application-held locks](document-model.md#computation-stability-v1-boundary-and-deferred-locks).
Keep Q01's per-entity read consistency and batch atomicity. Engine-enforced
table, set and graph freezes remain deferred.

## Who may enter

- The master arbitrates one namespace per database. Compare valid Unicode names
  ordinally, with case and whitespace preserved. Reject null, empty, whitespace-only
  and unrepresentable names. No normalization, path interpretation or truncation.
- Shared holders coexist. Exclusive conflicts with every holder of the same
  name. Serve requests in master arrival order, grouping
  contiguous shared requests. A queued writer stops new readers from passing it.
  An immediate try observes the same order.
- Every acquisition stands alone. Two callers on one child contend like callers
  on different machines. Shared acquisitions each need their own release. An
  exclusive holder requesting the same name again waits like any other caller.
  No recursion privilege, conversion, group acquisition or deadlock detection.
  Applications taking several names should use a consistent order.
- A grant belongs to one acquisition on one connection lifetime, or to one
  acquisition on the local master instance. A handle carries that ownership
  across awaits. Entity operations have no handle argument or ambient owner.
  Names, acquisition identities, write operation IDs and database positions
  serve different purposes.

## When acquisition succeeds

1. The master grants the request and captures its published position with the
   grant, after all changes required by the previous handoff have been published.
2. A child waits until it has applied that position in the same history, including
   complete batches and indexes. The grant remains held during this wait.
3. Before returning the handle, the child checks that the original connection
   and grant are still valid. A replacement connection cannot complete the wait
   on behalf of the old one. A local grant needs no network round trip.

Consequently, a read on the acquiring instance after a successful handoff can see
the preceding holder's completed writes or later changes. This guarantee depends
on continued ownership. Reading through some other replica gets no such guarantee.

Both acquire methods wait within a finite limit. Both try methods default to
no contention wait and accept an explicit wait. Only a confirmed refusal due
to contention returns an empty result from a try. An unanswered request, a
disconnected master or a failed position wait is an error. A successful immediate
try can still take time to reach the master and apply its position.

If cancellation or expiry wins before delivery, remove the waiter or release
the exact grant, including a grant in transit. End the original connection if
cleanup cannot be confirmed. Never leave an invisible holder on a healthy
connection. After delivery, cancelling the acquisition token has no effect on
ownership. The application must dispose the handle. There is no lease expiry.

A child whose stream is silent beyond the master's deadline (`PeerSilenceTimeout`)
is lost, and its grants end as they do on any loss. A child whose process is frozen
is such a child. This detects a lost connection. It is not a lease the application
renews. The application learns of it through the loss token of the handle
([Q99](../work/open-questions-answered.md#q99-does-a-frozen-child-keep-its-advisory-locks)).
A child that is cut off from the network but still runs can learn of it after the
lock has gone on: up to a third of the timeout later when both nodes set the same
value, unless the child is held up, the network failed in one direction first, or
the master ended the connection sooner for another reason or was itself replaced
([the bound](../design/milestone-1-engine-contract.md#a-connection-on-the-master)).

## Release, uncertain writes and loss

**Chosen rule, option B.** Keep incompatible requests waiting until every covered
write or batch has either published or definitively lost the ability to publish
on this master. A successful storage commit can still await publication. A lost
reply, timeout, cancellation or an unknown operation status proves neither outcome.

| Event | Required action |
| --- | --- |
| Ordinary disposal | Release only that grant. Await confirmation from the master. Concurrent or repeated disposal shares the same outcome. |
| An earlier write has uncertain outcome at release | Keep the conflict until earlier accepted attempts with uncertain outcomes from that connection settle. Include a request handed to the coordinator but still awaiting admission. Later submissions on a live connection cannot extend this wait. |
| Connection ends | Close it to submissions. Remove its waiters. Retain conflicts for its outstanding grants until **all** attempts accepted from that connection settle. Include work still running after the reply path disappears. |
| Release confirmation is missing at the deadline | Retire the original connection locally, invalidate its handles, signal loss and report diagnostics. Complete disposal without throwing solely for the missing acknowledgement. The master cleans up on detecting loss. A grant already released stays released. |
| Master stops or faults | Stop granting locks. No claim survives restart. Normal database recovery governs which writes survive. |

A complete submission racing closure must either be covered or be definitively
refused. Joining an existing write by operation ID must preserve its outcome
and cannot turn it into a second write. Apply the same ordering guarantee to
local master callers. No application must supply a connection ID.

**Example.** A holds Exclusive. The master at position 104 takes responsibility
for A's batch. A loses its reply and releases or disconnects. B requests Shared.
If the batch publishes at 105, B must reach at least 105 before receiving its
handle. If the batch is definitively rejected, B can proceed at 104. If the
outcome is still unresolved, B can time out. Expiry never makes a grant safe.

The child signals detected loss through the handle's loss token. Ordinary release
does not signal loss. Resume, reload and restart never renew ownership. The two
ends can detect loss at different times. Disposal after local retirement cannot
promise immediate remote cleanup. A delayed message can only affect the original
acquisition. To resume protected work, acquire again and reread the relevant data.
Resolve an uncertain write by its operation ID before deciding whether to repeat it.

## Costs and alternatives

- Immediate reassignment on disconnect permits B to read at 104 just before
  A's accepted change appears at 105. Waiting for the grant position alone
  cannot prevent that race.
- Entity writes carry no lock identity. An unrelated uncertain write on the
  same connection can delay release. Losing confirmation can also invalidate
  unrelated handles on that connection. A queued request must leave receivers
  free to make progress on replies, replication and cleanup.
- A lease would add expiration and renewal while application code might still
  be running. A loss token reports detection and cannot stop a paused caller,
  a new write through another connection or an external side effect. Rejecting
  stale owners at a resource would require every such resource to check ownership.
  This decision introduces no such enforcement.
- The [Q59](../work/open-questions-answered.md#q59-reading-several-entities-linked-by-references-as-one-consistent-set)
  alternative checks one root version before and after the reads. It stays local
  when every writer changes that root in the same batch and the reader can retry.
  A remote lock instead requires the master even for an uncontended shared read.
- A child could refuse every write after a loss until its lost handles are disposed. That
  would protect a caller who ignores the loss token, but one long holder would stop all
  writes of its node. Not built.
