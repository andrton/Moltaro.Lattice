using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;
using Moltaro.Lattice.Storage.Values;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// The writes of a child: each is forwarded to its master over the one connection of the child, and the
// call returns once the master has executed it and this child has applied it
// (docs/decisions/replication-and-hosting.md, "Completion of a write forwarded through a child";
// docs/decisions/session-consistency.md). docs/design/milestone-1-engine-contract.md, "A write through a
// child", walks through the path across the two nodes, the steps of a call, a write batch and how a call
// ends.
//
// What it guarantees. The session is bound to the history of the child before anything is queued, so the
// session of a write the master committed always moves to its position. Until the sender of the connection
// (ChildSender) takes a call its token withdraws it, and a call refused before it is queued leaves nothing
// reachable; from then on the call waits for the real outcome. Each stage decides by the precedence of
// docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance". A committed write succeeds
// only when this child has applied it within its budget and still serves at that decision; a wait for the
// application that ends any other way, the close of the child included, ends in SynchronizationTimeout
// with the committed position, never as not executed, since the write must not be repeated. A write
// batch is one call and one request, applied at its one position, and no part of it is acknowledged. A
// write reserves the estimate of a write unit before its request is encoded and the encoded length of
// the request before it is queued, released at the reply, as docs/design/storage-and-maintenance.md,
// "The memory budget", says; a write the budget cannot hold is WriteRejected with Memory unless a
// condition that outranks it holds (RefusalForMemory), and nothing is sent.
//
// The waits, and how each ends. The wait for the reply has no timeout and no token, once the sender has
// taken the call, as a write of a master after its dispatch: it ends with the reply, with the end of the
// connection, and with the close of the child, which ends the connection; a master that vanishes without
// ending the connection keeps it waiting, since reconnection is not built yet (exception X6). The wait for
// the application has the timeout of the call, and the loss of the master, a fault and the close end it.
internal sealed class Forwarder
{
    private readonly PositionClock _clock;
    private readonly InstanceLifecycle _lifecycle;
    private readonly MemoryBudget _budget;

    // How long a write waits for its application when its session does not say.
    private readonly TimeSpan _synchronizationTimeout;

    // What a test of the engine runs when the memory of the child refuses a write, before the call is
    // decided again (EngineTestInputs.BeforeChildMemoryRefusalDecision); null otherwise.
    private readonly Action? _beforeMemoryRefusalDecision;

    // The sender of the connection while the child follows its master; null before and once it has lost
    // it (Following.Follower).
    private volatile ChildSender? _sender;

    public Forwarder(PositionClock clock, InstanceLifecycle lifecycle, TimeSpan synchronizationTimeout, MemoryBudget budget,
        Action? beforeMemoryRefusalDecision = null)
    {
        _clock = clock;
        _lifecycle = lifecycle;
        _synchronizationTimeout = synchronizationTimeout;
        _budget = budget;
        _beforeMemoryRefusalDecision = beforeMemoryRefusalDecision;
    }

    // The child follows its master, and its writes go through the sender of the connection.
    public void Attach(ChildSender sender) => _sender = sender;

    // The child has lost its master: every write from now on is Unavailable, and a wait for a position it
    // has not reached ends at once (Lost in the lifecycle, and the wake of the clock). Called once the
    // follower has published what it applied, and before the child ends its side of the connection, so
    // that the master's close, which waits for that, finds the child marked.
    public void LoseMaster()
    {
        _sender = null;
        _lifecycle.Lose();
        _clock.WakeAll();
    }

    // A write of the child (docs/design/milestone-1-engine-contract.md, "A write through a child"). The values
    // are those of a complete entity for an insert, a replace and an upsert, and null for a delete. Every
    // refusal comes through the task.
    public ValueTask<LatticeWriteResult> WriteAsync(
        EntityTable table,
        WriteKindEnum kind,
        EntityKey key,
        object?[]? values,
        UpdateInput? update,
        LatticeRevision? expectedRevision,
        LatticeSession? session,
        CancellationToken cancellationToken)
    {
        ChildSender sender;
        ForwardedCall call;
        var estimate = 0L;

        try
        {
            sender = Begin(session, cancellationToken);
            estimate = Reserve(table, update, session, cancellationToken);
            var request = Request(table, kind, key, values, update, expectedRevision, session?.MinPosition);
            if (!_budget.TryReserve(request.BodyLength))
            {
                throw RefusalForMemory(RootWriter.RefusalForMemory(table.Layout), session, cancellationToken);
            }

            estimate += request.BodyLength;
            call = new ForwardedCall(request, table.EntityType, _lifecycle, UpdateReplies.Of(update));
        }
        catch (Exception exception)
        {
            Release(estimate);
            return Refused(exception, cancellationToken);
        }

        return ForwardAsync(sender, call, session, estimate, charge: null, cancellationToken);
    }

    // A write batch of the child (docs/design/milestone-1-engine-contract.md, "A write through a child"): its
    // members, in their order, as one request, which its master executes as one write
    // (docs/design/write-path.md, "A write batch"), with the roots the batch of the core encoded when they were
    // added. The members are not kept once the request is written, so their roots are held only until then.
    // Every refusal comes through the task.
    public ValueTask<LatticeWriteResult> WriteBatchAsync(BatchMember[] members, BatchInputCharge charge, LatticeSession? session,
        CancellationToken cancellationToken)
    {
        ChildSender sender;
        ForwardedCall call;
        var estimate = 0L;

        try
        {
            sender = Begin(session, cancellationToken);
            var request = BatchRequest(members, session?.MinPosition);
            if (!_budget.TryReserve(request.BodyLength))
            {
                throw RefusalForMemory(WriteRejection.Of(LatticeLimitEnum.Memory), session, cancellationToken);
            }

            estimate = request.BodyLength;
            call = new ForwardedCall(request, EntityTypesOf(members), _lifecycle, UpdateReplies.Of(members));
        }
        catch (Exception exception)
        {
            Release(estimate);
            return Refused(exception, cancellationToken);
        }

        return ForwardAsync(sender, call, session, estimate, charge, cancellationToken);
    }

    // Reserves the estimate of a write of the child (docs/design/milestone-1-engine-contract.md, "A write
    // through a child") and returns it; with nothing reserved when the budget cannot hold it, refused as
    // RefusalForMemory decides.
    private long Reserve(EntityTable table, UpdateInput? update, LatticeSession? session, CancellationToken cancellationToken)
    {
        var commands = update is null ? 0 : UpdateCommands.Length(table.Layout.Structure, update.Commands);
        var estimate = BatchInputCharge.WriteBytes(commands);

        if (!_budget.TryReserve(estimate))
        {
            throw RefusalForMemory(RootWriter.RefusalForMemory(table.Layout), session, cancellationToken);
        }

        return estimate;
    }

    // The refusal of a write the memory of the child cannot hold, which is the lowest condition at the call
    // (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance"). It is read after the
    // decision at the call, so the call is decided again with it as the evidence read first: a close, a
    // fault, a loss of the master or a token that came meanwhile outranks it, and the closed charge of the
    // budget never decides the outcome alone. WriteRejected with Memory otherwise.
    private Exception RefusalForMemory(LatticeException memory, LatticeSession? session, CancellationToken cancellationToken)
    {
        _beforeMemoryRefusalDecision?.Invoke();

        return RefusalAtCall(_sender, session, cancellationToken) ?? memory;
    }

    private void Release(long estimate)
    {
        if (estimate != 0)
        {
            _budget.Release(estimate);
        }
    }

    private static LatticeException NoMaster() =>
        new(LatticeErrorEnum.Unavailable, "This child has no connection to its master: the write was not executed.");

    // A refusal before anything is queued, as the task of the call: cancelled for its token, failed otherwise.
    private static ValueTask<LatticeWriteResult> Refused(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<LatticeWriteResult>(cancellationToken)
            : ValueTask.FromException<LatticeWriteResult>(exception);

    // The checks of step 1 of a call (docs/design/milestone-1-engine-contract.md, "A write through a child"):
    // the decision at the call (RefusalAtCall), then the session bound before anything is queued. The
    // sender of the connection is looked for before the request is encoded.
    private ChildSender Begin(LatticeSession? session, CancellationToken cancellationToken)
    {
        var sender = _sender;

        if (RefusalAtCall(sender, session, cancellationToken) is { } refusal)
        {
            throw refusal;
        }

        if (session is not null)
        {
            _clock.Bind(session);
        }

        return sender!;
    }

    // The decision of a write at its call (docs/design/milestone-1-engine-contract.md, "The lifecycle of an
    // instance"), which reads its evidence, the sender and the history of the session, then the state,
    // and the token last: cancelled (OperationCanceledException), then Closed (ObjectDisposedException),
    // then Faulted or not Ready (Unavailable), then a session of another history (HistoryMismatch), then no
    // master (Unavailable, not executed). Null when the call goes on; the memory of the child is looked at
    // after it (RefusalForMemory).
    private Exception? RefusalAtCall(ChildSender? sender, LatticeSession? session, CancellationToken cancellationToken)
    {
        var otherHistory = session?.MinPosition is { } position && position.History != _clock.History;
        var state = _lifecycle.Read();

        if (cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException(cancellationToken);
        }

        if (state.RefusalIfNotReady() is { } refusal)
        {
            return refusal;
        }

        if (otherHistory)
        {
            return PositionClock.OtherHistory();
        }

        return sender is null ? NoMaster() : null;
    }

    // Steps 3 and 4 of a call (docs/design/milestone-1-engine-contract.md, "A write through a child"): the
    // queue of the sender, the reply, and the wait until this child has applied the position of a write its
    // master committed. The estimate of the write, the length of its request included, and the charge of a
    // batch, are released once its reply has come or its call has ended.
    private async ValueTask<LatticeWriteResult> ForwardAsync(ChildSender sender, ForwardedCall call, LatticeSession? session, long estimate,
        BatchInputCharge? charge, CancellationToken cancellationToken)
    {
        ForwardedReply reply;

        try
        {
            call.WithdrawOn(cancellationToken);

            // The sender ended since it was read: the call was never queued, and it is decided as at the call,
            // with no master, unless its token withdrew it first, whose outcome it then has.
            if (!sender.TryQueue(call) && call.TryEnd())
            {
                throw RefusalAtCall(sender: null, session, cancellationToken)!;
            }

            reply = await call.Outcome.ConfigureAwait(false);
        }
        finally
        {
            Release(estimate);
            charge?.Dispose();
        }

        if (reply.Refusal is { } refusal)
        {
            throw refusal;
        }

        var result = reply.Result!.Value;

        try
        {
            await WaitForApplicationAsync(result.Position, session?.SynchronizationTimeout ?? _synchronizationTimeout).ConfigureAwait(false);
        }
        finally
        {
            // The write is committed whatever ended the wait: the session depends on it.
            session?.Advance(result.Position);
        }

        call.Updates?.Apply(reply.Bits);
        return result;
    }

    // The request of the write (docs/design/milestone-1-engine-contract.md, "A write through a child", step 2
    // of a call).
    private static OutgoingMessage Request(EntityTable table, WriteKindEnum kind, in EntityKey key, object?[]? values,
        UpdateInput? update, LatticeRevision? expectedRevision, LatticePosition? minimumPosition)
    {
        var request = new OutgoingMessage();
        var layout = table.Layout;

        ForwardEncoding.WriteRequestHead(request, kind, (uint)table.EntityType.Id, expectedRevision, minimumPosition);
        table.Keys.WriteKey(key, request);

        if (update is not null)
        {
            WriteUpdate(request, layout.Structure, update);
        }
        else if (kind != WriteKindEnum.Delete)
        {
            var writer = new RootWriter(layout, ExportedValues.OfRoot(layout));

            try
            {
                RootValues.Write(ref writer, table.EntityType, values!);
                ForwardEncoding.WriteRootLength(request, RootEnvelope.Size + writer.ExportLength);
                RootEnvelope.Write(request, (uint)table.EntityType.Id, lastMutation: 0, member: 0);
                writer.Export(request);
            }
            catch
            {
                writer.Abandon();
                throw;
            }
        }

        request.Complete();

        return request;
    }

    // The request of a write batch (Replication.Forwarding.ForwardEncoding): its head, then each member as the
    // part of a request before its minimum position, its key, and but for a delete the length of its root and
    // the root after its envelope, the last mutation and the member 0.
    private static OutgoingMessage BatchRequest(BatchMember[] members, LatticePosition? minimumPosition)
    {
        var request = new OutgoingMessage();

        ForwardEncoding.WriteBatchHead(request, minimumPosition, members.Length);

        foreach (ref readonly var member in members.AsSpan())
        {
            var table = member.Table;
            var typeId = (uint)table.EntityType.Id;

            ForwardEncoding.WriteMemberHead(request, member.Kind, typeId, member.ExpectedRevision);
            table.Keys.WriteKey(member.Key, request);

            if (member.Update is { } update)
            {
                WriteUpdate(request, table.Layout.Structure, update);
                continue;
            }

            if (member.Kind == WriteKindEnum.Delete)
            {
                continue;
            }

            ForwardEncoding.WriteRootLength(request, RootEnvelope.Size + member.Root.Length);
            RootEnvelope.Write(request, typeId, lastMutation: 0, member: 0);

            foreach (var piece in member.Root)
            {
                request.Write(piece.Span);
            }
        }

        request.Complete();

        return request;
    }

    private static void WriteUpdate(OutgoingMessage request, StructureLayout layout, UpdateInput update)
    {
        ForwardEncoding.WriteRootLength(request, UpdateCommands.Length(layout, update.Commands));
        UpdateCommands.Write(request, layout, update.Commands);
    }

    // The entity types of the members, in their order, in which a refusal of the batch names its unique index.
    private static LatticeEntityType[] EntityTypesOf(BatchMember[] members)
    {
        var entityTypes = new LatticeEntityType[members.Length];

        for (var place = 0; place < members.Length; place++)
        {
            entityTypes[place] = members[place].Table.EntityType;
        }

        return entityTypes;
    }

    // Waits until this child has applied the position of a write its master committed
    // (docs/design/milestone-1-engine-contract.md, "A write through a child"). The wait decides as a wait for
    // a position; any end of it other than success, the close of the child at the call included, is
    // SynchronizationTimeout with the committed position.
    private async ValueTask WaitForApplicationAsync(LatticePosition committed, TimeSpan timeout)
    {
        try
        {
            await _clock.WaitAsync(committed, timeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is LatticeException or ObjectDisposedException)
        {
            // A late position may be visible when the caller observes a timeout. The underlying
            // failure names what ended the wait: the timeout, the loss of the master, a fault or the close.
            throw new LatticeException(
                LatticeErrorEnum.SynchronizationTimeout,
                $"The master committed the write at position {committed}. This child could not confirm application within its synchronization deadline. " +
                $"{exception.Message} Do not submit the write again. Operations that require this position wait for it or fail.",
                exception)
            {
                CommittedPosition = committed,
            };
        }
    }
}
