using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// The writes of a child: each is forwarded to its master over the one connection of the child, and the
// call returns once the master has executed it and this child has applied it. docs/design/milestone-1-engine-contract.md,
// "A write through a child", walks through the steps of a call, a write batch and how a call ends, and "The lifecycle of an
// instance" gives the precedence each stage decides by. No lock of its own: the queue of a connection is PendingRequests.
internal sealed class Forwarder
{
    private volatile PositionClock _clock;
    private readonly InstanceLifecycle _lifecycle;
    private readonly MemoryBudget _budget;

    // How long a write waits for its application on this child.
    private readonly TimeSpan _synchronizationTimeout;

    // Tests can hold a write before admission or at a refusal of memory.
    private readonly EngineTestInputs? _testInputs;

    // The clock a wait for the reserve for one delete is bounded on, the child's clock of delivery.
    private readonly TimeProvider _deliveryTime;

    private readonly DeleteReserve _deleteReserve;

    // Why the child did not reach a master at its last attempt (Following.FollowingLoop).
    private readonly Func<Exception?>? _attemptFailure;

    // The sender of the connection while the child follows its master; null before, and from a loss until the child is back
    // (Following.Follower). A call keeps the sender it began with, so that it never finds the queue of a later connection.
    private volatile ChildSender? _sender;

    public Forwarder(PositionClock clock, InstanceLifecycle lifecycle, TimeSpan synchronizationTimeout, TimeSpan slowPeerTimeout,
        MemoryBudget budget, EngineTestInputs? testInputs, Func<Exception?>? attemptFailure = null)
    {
        _clock = clock;
        _lifecycle = lifecycle;
        _synchronizationTimeout = synchronizationTimeout;
        _budget = budget;
        _testInputs = testInputs;
        _deliveryTime = testInputs?.DeliveryTime ?? TimeProvider.System;
        _deleteReserve = new DeleteReserve(budget, slowPeerTimeout, _deliveryTime);
        _attemptFailure = attemptFailure;
    }

    // The follower publishes the master's current generation between
    // complete messages. A retry already carries its original generation.
    private long _generation;

    public long Generation
    {
        get => Volatile.Read(ref _generation);
        set => Volatile.Write(ref _generation, value);
    }

    // The clock of the load that this child has or gets, where a write waits for its application (OpenInstance.GoOnWith).
    public PositionClock Clock
    {
        set => _clock = value;
    }

    // The child follows its master, and its writes go through the sender of the connection.
    public void Attach(ChildSender sender) => _sender = sender;

    // For the inspection of the tests: the arrays the calls of the connection hold beside their bodies.
    public void ReportHeld(List<HeldArray> held) => _sender?.ReportHeld(held);

    // The child has lost its master: a write is Unavailable until the next Attach. Called once the queue of the connection
    // has stopped and before the child ends its side of it.
    public void Detach() => _sender = null;

    // A write of the child (docs/design/milestone-1-engine-contract.md, "A write through a child"). The values
    // are those of a complete entity for an insert, a replace and an upsert, and null for a delete. Every
    // refusal comes through the task.
    public ValueTask<LatticeWriteResult> WriteAsync(
        EntityTable table,
        WriteKindEnum kind,
        EntityKey key,
        object?[]? values,
        UpdateInput? update,
        ExpectedState? expected,
        LatticeOperationId id,
        byte[]? keyWidths,
        CancellationToken cancellationToken)
    {
        var estimate = 0L;

        try
        {
            var sender = Begin(cancellationToken);
            var mayClaim = kind != WriteKindEnum.Delete && table.HasUniqueIndex;
            var writeEstimate = EstimateOf(table, update, mayClaim ? key.AttemptBytes : 0);
            var reserved = _budget.TryReserveTakingIdle(writeEstimate);
            if (reserved)
            {
                estimate = writeEstimate;
            }
            else if (kind != WriteKindEnum.Delete)
            {
                throw RefusalForMemory(sender, RootWriter.RefusalForMemory(table.Layout), cancellationToken);
            }

            var request = new OutgoingMessage();
            ForwardEncoding.WriteRequestHead(request, id);
            RequestEncoding.Write(request, table, kind, key, values, update, expected, keyWidths);
            request.Complete();

            var type = kind == WriteKindEnum.Delete ? null : table.EntityType;
            var updates = UpdateReplies.Of(update);
            var call = new ForwardedCall(request, type, mayClaim ? key.AttemptedKey() : null, sender, updates) { OperationId = id };
            if (reserved && _budget.TryReserveTakingIdle(request.BodyLength))
            {
                estimate += request.BodyLength;
                return QueueAsync(call, updates, estimate, charge: null, cancellationToken);
            }

            if (kind != WriteKindEnum.Delete)
            {
                throw RefusalForMemory(sender, RootWriter.RefusalForMemory(table.Layout), cancellationToken);
            }

            if (request.FrameCount != 1)
            {
                throw RefusalForMemory(sender, RefusalOfLongDelete(table), cancellationToken);
            }

            Release(estimate);
            estimate = 0;
            return DeleteWithReserveAsync(table, call, _deliveryTime.GetTimestamp(), cancellationToken);
        }
        catch (Exception exception)
        {
            Release(estimate);
            if (exception is LatticeException refusal)
            {
                refusal.OperationId = id;
            }

            return Refused(exception, cancellationToken);
        }
    }

    // A write batch of the child (docs/design/milestone-1-engine-contract.md, "A write through a child"): its
    // members, in their order, as one request, which its master executes as one write
    // (docs/design/write-path.md, "A write batch"), with the roots the batch of the core encoded when they were
    // added. The request refers to those roots, so their charge passes from the builder to the request, which
    // returns it when it is released with the rest of its charge; the builder returns the rest of its own at the reply.
    // Every refusal comes through the task.
    public ValueTask<LatticeWriteResult> WriteBatchAsync(BatchMember[] members, object?[]? attempted, BatchInputCharge charge,
        LatticeOperationId id, CancellationToken cancellationToken)
    {
        var estimate = 0L;

        try
        {
            var sender = Begin(cancellationToken);
            var request = new OutgoingMessage();
            ForwardEncoding.WriteRequestHead(request, id);
            RequestEncoding.Write(request, members);
            request.Complete();

            var updates = UpdateReplies.Of(members);
            var call = new ForwardedCall(request, EntityTypesOf(members), attempted, sender, updates) { OperationId = id };
            var total = checked(call.RequestBytes - request.ReferredLength + AttemptBytes(attempted));
            if (!_budget.TryReserveTakingIdle(total))
            {
                throw RefusalForMemory(sender, WriteRejection.Of(LatticeLimitEnum.Memory), cancellationToken);
            }

            charge.Take(request.ReferredLength);
            estimate = total + request.ReferredLength;
            return QueueAsync(call, updates, estimate, charge, cancellationToken);
        }
        catch (Exception exception)
        {
            Release(estimate);
            if (exception is LatticeException refusal)
            {
                refusal.OperationId = id;
            }

            return Refused(exception, cancellationToken);
        }
    }

    // A batch already paid for its composite keys and fixed scalar boxes.
    // The child's extra input is the attempt array and each scalar text it
    // holds until the reply, when the encoded roots may already be gone.
    private static long AttemptBytes(object?[]? attempted)
    {
        if (attempted is null)
        {
            return 0;
        }

        var bytes = MemoryBudget.ArrayBytes<object?>(attempted.Length);
        foreach (var key in attempted)
        {
            if (key is string text)
            {
                bytes = checked(bytes + BatchInputCharge.TextBytes(text));
            }
        }

        return bytes;
    }

    // The estimate of a write of the child (docs/design/milestone-1-engine-contract.md, "A write through a
    // child"), beside its request.
    private static long EstimateOf(EntityTable table, UpdateInput? update, long attempt)
    {
        var commands = update is null ? 0 : UpdateCommands.Length(table.Layout.Structure, update.Commands);

        return BatchInputCharge.WriteBytes(checked(commands + attempt));
    }

    // A single delete the memory of the child cannot hold, whose request is one frame: it takes the reserve for
    // one delete, waiting while another delete holds it (DeleteReserve.TakeAsync), and is decided at the call
    // again once it holds it, since it may have waited. A wait counts in the one deadline of the call, which
    // then runs on through its queue from its call (ForwardedCall.WaitedFrom).
    private async ValueTask<LatticeWriteResult> DeleteWithReserveAsync(EntityTable table, ForwardedCall call, long started,
        CancellationToken cancellationToken)
    {
        ValueTask<LatticeWriteResult> reply;

        try
        {
            bool waited;

            try
            {
                waited = await _deleteReserve.TakeAsync(started, call.Sender.Disconnected, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The child lost its master, or closed, while the delete waited for the reserve.
                throw RefusalAtCall(call.Sender, cancellationToken) ?? NoMaster();
            }

            if (waited)
            {
                call.WaitedFrom = started;
            }

            reply = QueueWithReserve(table, call, cancellationToken);
        }
        catch (LatticeException refusal)
        {
            refusal.OperationId = call.OperationId;
            throw;
        }

        return await reply.ConfigureAwait(false);
    }

    // For the delete that holds the reserve: its estimate and its request are lent from the reserve, and its
    // call keeps both and gives the reserve back with its request (ForwardedCall.ReleaseRequest). A refusal before
    // admission gives them back here.
    private ValueTask<LatticeWriteResult> QueueWithReserve(EntityTable table, ForwardedCall call, CancellationToken cancellationToken)
    {
        var bytes = BatchInputCharge.WriteBytes(0) + call.Request.BodyLength;
        var reserved = false;

        try
        {
            if (RefusalAtCall(call.Sender, cancellationToken) is { } refusal)
            {
                throw refusal;
            }

            if (!_deleteReserve.TryReserve(bytes))
            {
                throw RefusalForMemory(call.Sender, RootWriter.RefusalForMemory(table.Layout), cancellationToken);
            }

            reserved = true;
            call.Reserve = _deleteReserve;

            // What QueueAsync leaves to the reply beside the request is nothing: the call keeps the estimate.
            return QueueAsync(call, updates: null, call.Request.BodyLength, charge: null, cancellationToken);
        }
        catch
        {
            call.Reserve = null;
            if (reserved)
            {
                _budget.Release(bytes);
            }

            _deleteReserve.Return();
            throw;
        }
    }

    // The refusal of a write the memory of the child cannot hold, which is the lowest condition at the call
    // (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance"). It is read after the
    // decision at the call, so the call is decided again with it as the evidence read first: a close, a
    // fault, a loss of the master or a token that came meanwhile outranks it, and the closed charge of the
    // budget never decides the outcome alone. WriteRejected with Memory otherwise.
    private Exception RefusalForMemory(ChildSender sender, LatticeException memory, CancellationToken cancellationToken)
    {
        _testInputs?.BeforeChildMemoryRefusalDecision?.Invoke();

        return RefusalAtCall(sender, cancellationToken) ?? memory;
    }

    private void Release(long estimate)
    {
        if (estimate != 0)
        {
            _budget.Release(estimate);
        }
    }

    // The reserve for one delete holds the request of a delete sent in one frame (Headroom.ChildDeleteReserveBytes):
    // a longer one is refused for what it is, not for its entity.
    private static LatticeException RefusalOfLongDelete(EntityTable table) =>
        new(LatticeErrorEnum.WriteRejected,
            $"The memory budget of this child cannot hold the request of this delete of {table.EntityType.Name}, which takes more than one frame, and the memory it keeps for one delete holds a request of one frame only.")
        {
            Limit = LatticeLimitEnum.Memory,
        };

    private LatticeException NoMaster() =>
        NotExecutedFailure.Because("This child has no connection to its master.", _attemptFailure?.Invoke());

    // A refusal before anything is queued, as the task of the call: cancelled for its token, failed otherwise.
    private static ValueTask<LatticeWriteResult> Refused(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<LatticeWriteResult>(cancellationToken)
            : ValueTask.FromException<LatticeWriteResult>(exception);

    // The checks of step 1 of a call (docs/design/milestone-1-engine-contract.md, "A write through a child"):
    // the decision at the call (RefusalAtCall). The sender of the connection is looked for before the request
    // is encoded.
    private ChildSender Begin(CancellationToken cancellationToken)
    {
        var sender = _sender;

        if (RefusalAtCall(sender, cancellationToken) is { } refusal)
        {
            throw refusal;
        }

        return sender!;
    }

    // The decision of a write at its call (docs/design/milestone-1-engine-contract.md, "The lifecycle of an
    // instance"), which reads its evidence, the sender, then the state, and the token last: cancelled
    // (OperationCanceledException), then Closed (ObjectDisposedException), then Faulted or not Ready
    // (Unavailable), then no master (Unavailable, not executed). Null when the call goes on; the memory of
    // the child is looked at after it (RefusalForMemory).
    private Exception? RefusalAtCall(ChildSender? sender, CancellationToken cancellationToken)
    {
        var disconnected = sender is null || sender.Ended;
        var state = _lifecycle.Read();

        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException(cancellationToken);
        }

        if (state.RefusalIfNotReady() is { } refusal)
        {
            return refusal;
        }

        return disconnected ? NoMaster() : null;
    }

    // A refused call never entered the queue. Rank its token and the instance
    // as at entry, even if cancellation ran during registration.
    private ValueTask<LatticeWriteResult> QueueAsync(ForwardedCall call, UpdateReplies? updates, long estimate, BatchInputCharge? charge,
        CancellationToken cancellationToken)
    {
        var outcome = call.Outcome;
        estimate -= call.RequestBytes;
        try
        {
            _testInputs?.BeforeChildWriteAdmission?.Invoke(call.Sender, call);
            if (!call.Sender.TryQueue(call, cancellationToken))
            {
                throw RefusalAtCall(sender: null, cancellationToken)!;
            }
        }
        catch
        {
            call.Abandon();
            throw;
        }

        // Admission transfers the body charge to the connection. It can outlive
        // this caller when a master refuses the request after its first frame.
        return AwaitReplyAsync(outcome, updates, estimate, charge);
    }

    // A continuation of the caller can keep the asynchronous state alive after
    // completion. Give it only the reply and update outcomes, never the request.
    private async ValueTask<LatticeWriteResult> AwaitReplyAsync(Task<ForwardedReply> outcome, UpdateReplies? updates, long estimate,
        BatchInputCharge? charge)
    {
        try
        {
            await outcome.ConfigureAwait(false);
        }
        finally
        {
            Release(estimate);
            charge?.Dispose();
        }

        if (outcome.Result.Refusal is { } refusal)
        {
            throw refusal;
        }

        _testInputs?.BeforeChildApplicationWait?.Invoke();
        await WaitForApplicationAsync(outcome.Result.Result!.Value).ConfigureAwait(false);

        // Read again from its task: a copy kept over the wait would add the bytes of a reply to every write.
        var reply = outcome.Result;

        updates?.Apply(reply.Bits);
        return reply.Result!.Value;
    }

    // A disconnected or expired lookup supplies no evidence. Cancelling a
    // lookup after send ends only this wait. The pending queue still owns
    // the body until the answer or the connection's finite deadline.
    public async ValueTask<LatticeOperationStatus> StatusAsync(LatticeOperationId id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sender = _sender;
        if (sender is null || sender.Ended)
        {
            return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
        }

        var request = new OutgoingMessage();
        ForwardEncoding.WriteStatusRequest(request, id);
        request.Complete();
        var call = new ForwardedCall(request, entityType: null, attempted: null, sender, updates: null)
        {
            OperationId = id,
            IsStatus = true,
        };
        var outcome = call.Outcome;
        var length = call.RequestCharge;
        if (!_budget.TryReserveTakingIdle(length))
        {
            return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
        }

        var queued = false;
        try
        {
            queued = sender.TryQueue(call, cancellationToken);
            if (!queued)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
            }

            var reply = await outcome.WaitAsync(cancellationToken).ConfigureAwait(false);
            return reply.Status ?? new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
        }
        catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome)
        {
            return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
        }
        finally
        {
            if (!queued)
            {
                _budget.Release(length);
            }
        }
    }

    // The entity types of the members, in their order, in which a refusal of the batch names its unique index.
    private static LatticeEntityType?[] EntityTypesOf(BatchMember[] members)
    {
        var entityTypes = new LatticeEntityType?[members.Length];

        for (var place = 0; place < members.Length; place++)
        {
            if (members[place].Kind != WriteKindEnum.Delete)
            {
                entityTypes[place] = members[place].Table.EntityType;
            }
        }

        return entityTypes;
    }

    // Waits until this child has applied the position of a write its master committed
    // (docs/design/milestone-1-engine-contract.md, "A write through a child"). The wait decides as a wait for
    // a position; any end of it other than success, the close of the child at the call included, is
    // SynchronizationTimeout with the committed position.
    private async ValueTask WaitForApplicationAsync(LatticeWriteResult result)
    {
        try
        {
            await _clock.WaitAsync(result.Position, _synchronizationTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is LatticeException or ObjectDisposedException)
        {
            // A late position may be visible when the caller observes a timeout. The underlying
            // failure names what ended the wait: the timeout, a fault, the close, or a failover that lost the write.
            var reason = exception is ObjectDisposedException ? "This child closed before the wait began." : exception.Message;
            throw new LatticeException(
                LatticeErrorEnum.SynchronizationTimeout,
                $"The master committed the write at position {result.Position}. This child could not confirm application. " +
                $"{reason} Do not submit the write again. Operations that require this position wait for it or fail.",
                exception)
            {
                CommittedPosition = result.Position,
                OperationId = result.OperationId,
            };
        }
    }
}
