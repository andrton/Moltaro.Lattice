# S34 and S34A · Reconnection and advisory locks

**Joint review completed on 15 December 2026.** The S34 developer confirmed
parallel development and recorded four integration requirements in the S34 brief
on `epic-1/sprint-33-bounded-delivery` at `f97add6b`, extended at `f9c679c0`.
The S34A branch now tests the [connection endpoints](#using-the-connection-endpoints)
and payload format directly. The socket paths and S34 reconnect paths still
need integration and verification.

| S34 evidence to record | S34A cases | Current boundary |
| --- | --- | --- |
| Old connection becomes unusable during a wait or after a grant | A06, A07, A11 | `Follower` observes loss. A resumed position wait cannot deliver a grant from the old connection. |
| Responsibility for accepted writes outlives the reply path | A08, A09 | `ChildConnection.End` and `RequestReceiver` need an ordered cutoff. Track the original outcome across a joined retry. |
| Lost release confirmation retires only the original connection | A10, A11 | Bind cleanup to that connection and grant. Test a delayed acknowledgement after reacquisition. |
| Timeout, frame size and progress under contention | A02, A04, A05, A12 | Recheck S33 limits before assigning frame kinds. Verify a waiter leaves the receiver free. |

The [decision](../../../decisions/advisory-locks.md) and
[acceptance cases A01–A12](s34a.md#acceptance) define the behavior. S34 keeps
the connection boundaries below. S34A owns grant lifetime, queues, write tracking
and cleanup. S34 does not need to introduce a lock API or placeholders.

- Work on a separate sprint branch cut from main. Leave the S33 sender, load
  queue, admission and wire changes alone. Assign frame numbers and the protocol
  version after S33 merges. Give acquisition IDs their own sequence.
- Integrate main after S33 and again after S33F. Recheck request encoding when
  S33F removes the session position. Keep tracking beside `ForwardedOrigin` so
  the receiver and coordinator need only the handoff points.
- S34 owns the race between ending a connection and accepting a request.
  S34A will rely on that boundary. If the work needs to move earlier, coordinate
  ownership first. Recheck the S34 methods and tests before closing A06–A12.

## Why the order matters

Two children on different machines coordinate changes to the same named resource.
The master has published position 104.

| Step | Child A | Master | Child B |
| --- | --- | --- | --- |
| 1 | Holds the exclusive lock and submits a batch | Takes responsibility for the batch. Publication is delayed. | Requests a shared lock on the same name |
| 2 | Loses the connection | Stops accepting work from that connection. Retains the conflict on that name. | Waits |
| 3 | May reconnect | Publishes A's batch at 105. Once all covered writes settle, grants B the lock with the current published position. | Receives a grant at 105 or later |
| 4 | Must acquire again to resume protected work | Continues normal replication | Applies through the grant position and checks that the grant still belongs to this connection before returning a handle |

If the master grants B at 104 in step 2, B can finish its position wait and read
before A's batch appears. A position wait alone cannot close this gap. If the batch
is definitively refused, B can proceed without waiting for a position it will never get.

## Responsibilities

| S34 owns | What S34A will do there |
| --- | --- |
| The child observes loss of the old connection, before a replacement becomes available. | Invalidate old handles, signal loss and fail pending acquisitions, including those waiting for local application. Never carry a lock request across reconnect. |
| The master stops taking requests from that connection, including on eviction or orderly close. | Remove queued requests. Keep held claims blocking incompatible grants until covered writes settle. The two sides can detect loss at different times. |
| The receiver hands a complete write or batch to the coordinator. | Associate responsibility with the originating connection before the write can outlive it. Order this step with connection shutdown so no write falls between the two. |
| Resume, reload or a restarted master establishes a new connection. | Require fresh acquisition even on the same history. Ignore late replies, cancellations and releases belonging to the former connection. |

If S34 allows ordinary position waits to survive reconnect, keep the old connection's
end observable independently of that wait. A lock request must be able to fail even
if the replacement child later reaches the requested position. Keep the receiver free
to process replication, acknowledgements and cancellation while other work waits.

## Release and loss

The application awaits protected writes before leaving `await using`. Repeated
`DisposeAsync` calls are safe. Normal disposal waits for the master to acknowledge
release of the specific grant. There is no separate `ReleaseAsync`.

| Event | Required behavior |
| --- | --- |
| Connection ends | Stop accepting submissions from it. Cover all writes and batches already handed to the coordinator, including those awaiting admission. Block conflicting grants until they settle. |
| A write outcome is uncertain when the application disposes on a live connection | Keep the conflict until earlier accepted writes with uncertain outcomes on that connection settle. A later submission must not extend this wait. A lost write reply alone proves neither success nor refusal. |
| Release cannot be confirmed within a bounded wait | End that specific connection, invalidate its handles, signal loss and report diagnostics. Complete disposal without throwing solely for the lost acknowledgement. The master applies disconnect cleanup to any grants still held. |

If the master already released the grant and only the reply was lost, cleanup
must leave a subsequent holder alone. Once the child has retired the connection,
returning from disposal does not promise that the master has already detected loss.
Other callers sharing the connection can lose their handles and pending requests.
Preserve the original write outcome and any exception from the protected work.

A covered attempt settles when its effects are published or it can no longer
publish on this master. A caller timeout, socket close or uncertain commit alone
cannot establish this. A faulted master grants nothing. A waiter may time out
while the master resolves the write. A timeout never authorizes reassignment.

Entity writes carry no lock name. Unrelated slow writes on the same connection
can therefore delay reassignment. Independent names on other connections remain
usable while the master can serve them.

## What S34A owns

- The master arbitrates named shared and exclusive claims per database. Independent
  callers on one child still contend for the same name and can hold different names
  concurrently. A handle identifies one grant on the original connection across
  awaits. Each acquisition names one resource. Atomic group acquisition is out of
  scope. Lock calls take no `LatticeSession`. The child obtains the position it
  must reach from the grant itself.
- All four acquisition methods support a per-call timeout. An immediate try
  skips the contention queue. Only confirmed contention can return `null`.
  A missing reply, loss during catch-up or cancellation must remain distinguishable.
- Cancellation can cross a grant in flight. S34A must retire that exact grant or
  end its connection if release cannot be established. A late release must never
  remove a newer grant. No lock survives a master restart.

**Limit of option B.** The former holder can keep running before it learns of loss.
An explicit retry on another connection, a fresh write without the lock or an
external side effect is outside this guarantee. The application must cooperate.
There is no multi-read snapshot or automatic ownership check on entity writes.

## What the S33 code shows

Inspected at `f97add6b` and unchanged at `f9c679c0`. Source paths are relative to
`src/Moltaro.Lattice.Engine/Engine`. Line numbers describe this snapshot only.

| Boundary | Evidence and integration check |
| --- | --- |
| Close versus receive | `Children/ChildConnection.cs` lines 109–118 mark the connection ended under `Tail.Writes`. The receive loop calls `requests.Accept` at 668. `Children/RequestReceiver.cs` lines 165–167 and 251–253 forward a single write or batch separately. Force a pause between decoding and registration in A08. |
| Child loss | `Child/Following/Follower.cs` line 199 calls `LoseMaster`. S34 must keep the original loss observable independently of any resumed position wait. Verify A06, A07 and A11. |
| Publication | `Writes/WriteExecutor.cs` lines 662–677 publish the position, release input and record the reply before committing delivery to the tail. A release notification must not run a grant or user code inside publication. Check A07 and A08 under pressure. |
| Refusal and replay | `Writes/ForwardedOrigin.cs` lines 60–80 release input in a refusal's finally block. Both `Writes/WriteCoordinator.Admission.cs` line 130 and `Writes/WriteCoordinator.cs` line 702 release replay input. Exercise refusal before admission, close, replay and fault. Count each tracked request once even during teardown. |

For the first row, prefer a short registration under the same lock as the end
check, followed by forwarding outside it. An alternative is to finish the receive
loop before declaring submission closed. The master cannot reassign based on
the ended flag alone.

### Why counting input releases alone is insufficient

- A duplicate may join an active attempt. `OperationReceipts.JoinAsync` can
  return `IndeterminateOutcome` at its deadline while the original is pending.
  `WriteCoordinator.ReplayAsync` then takes the refusal path, which releases
  the duplicate's input. That event says nothing conclusive about the original.
  In A09 hold the original on a different connection, join it from the holder,
  time out the join, release and verify the conflicting caller still waits.
- On a live connection, identify the earlier unresolved attempts at release.
  Waiting for a running count to reach zero would allow later work to prolong
  the wait. Counting completions without identifying attempts could let an
  unrelated later completion stand in for an earlier write.
- During durable recovery, an uncertain group may outlive the reply path.
  Keep conflicts until publication or definitive refusal. If recovery exhausts
  `PersistenceRecoveryTimeout` and the master faults, no grant can follow.

### Using the connection endpoints

1. Create a fresh `ChildLockConnection` and `MasterLockConnection` for one
   connection lifetime. The master uses the database's existing `AdvisoryLocks`
   and published clock. Use the child's own applied clock on the other end.
   A reconnect replaces both objects even when history and position match.
2. On the child the sender notification only wakes the sender. Drain
   `TryDequeue` in order, encoding with `LockCodec`. Keep release and
   cancellation behind their acquisition. Order protected writes before
   release, including a write still awaiting its outcome. A busy receiver
   must still process position updates, lock replies and cancellation.
3. On the master enter `AcceptAsync` in receive order without awaiting the
   previous result in the receiver. Schedule the reply on the originating
   connection only. Feed decoded replies to `Receive` on the same child
   endpoint. A caller waiting for the grant position leaves that loop free.
4. Bind `TryRegister` to each complete `ForwardedOrigin` before calling
   `Forward`, for both single and batch submissions. If registration fails,
   refuse the request and release its input exactly once. After success every
   path must reach publication or definitive refusal, including a shutdown
   between registration and admission. No local handle goes into a write.
5. Tie master `End` to the actual acceptance cutoff. Call child `End` on
   detected loss before exposing a replacement. The child's retirement
   notification must shut down that specific link and report diagnostics
   even if cancellation or release was the first operation to detect loss.
   Preserve the failure of the protected work.

The endpoint boundary is exercised directly in engine tests. The receiver
and sender still need the S33 memory and progress checks for the combined
traffic. In particular account for the queued payloads, active grants and
pending write registrations before enabling child calls.

### Integration checks still to run

Use the [acceptance cases](s34a.md#acceptance) for executable evidence. In
particular, distinguish a missing release from a missing acknowledgement, cover
a delayed old release after reacquisition and verify that a late callback cannot
retire the replacement connection. Recheck the [payload size](s34a.md#lock-payloads)
and submission deadlines against the merged S33 transport. Both roles already
enforce the encoded name limit before queueing.
