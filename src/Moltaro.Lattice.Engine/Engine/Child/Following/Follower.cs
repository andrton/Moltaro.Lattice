using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Locks;
using Moltaro.Lattice.Replication.Transactions;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Following;

// How a child follows its master over one connection: it receives the transactions, applies each
// whole and in order (ReceivedChanges), and tells the master what it has applied
// (docs/design/milestone-1-engine-contract.md, "Following the master"). One task runs it and holds no lock while
// it waits. What lives as long as the connection, its queue with its lock connection, its sender and its receiver
// of replies, is made, run and ended here (FollowingLoop makes the next one).
internal sealed class Follower
{
    private readonly MasterLink _link;

    private readonly ChildSender _sender;

    private readonly PendingRequests _pending;

    private readonly ReplyReceiver _replies;

    private readonly Forwarder _forwarder;

    private readonly InstanceLifecycle _lifecycle;

    private readonly PositionClock _clock;

    private readonly ReceivedChanges _changes;

    private readonly TransactionAssembler _assembler;

    private readonly TimeSpan _silenceTimeout;

    // For the tests of the engine: the link to the master, the changes being applied and the assembler of
    // transactions.
    internal MasterLink Link => _link;

    private volatile LatticeStatusReasonEnum _pause;

    // Why a master did not take the child back, after the end of the connection.
    private volatile LatticeStatusReasonEnum _refusal;

    // The advisory locks of this connection, for the database to attach once the child has caught up.
    public ChildLockConnection Locks => _pending.Locks;

    public int QueuedWrites => _pending.QueuedCount;

    // An independent storage fault can find both loops paused. Decide the
    // outstanding writes before waiting for either loop to return.
    public void EndRequests() => _pending.End();

    public LatticeStatusReasonEnum Pause => _pause;

    // Why the child is without its master, which its state says until it is back: the last answer of a master, or how the
    // connection ended. None while the connection stands.
    public LatticeStatusReasonEnum Loss
    {
        get
        {
            var refusal = _refusal;

            return refusal != LatticeStatusReasonEnum.None ? refusal : _pending.EndReason;
        }
    }

    public bool IsRefused => _refusal != LatticeStatusReasonEnum.None;

    public void Refuse(LatticeStatusReasonEnum reason) => _refusal = reason;

    // Once the connection has ended: whether the child had applied everything the master had published when it took the
    // child.
    public bool CaughtUp => _applied >= _end.Readiness;

    internal ReceivedChanges Changes => _changes;

    internal TransactionAssembler Assembler => _assembler;

    private readonly MemoryBudget _budget;

    private readonly EngineTestInputs? _inputs;

    private readonly Suspensions _suspensions;

    // Where the stream of the connection begins and what it has to bring until the child has caught up.
    private readonly LoadEndBody _end;

    // The sequence of the last transaction applied; the task of the follower is the only one that changes
    // it.
    private ulong _applied;

    public Follower(MasterLink link, LoadEndBody end, Forwarder forwarder, InstanceLifecycle lifecycle, PositionClock clock,
        ReceivedChanges changes, Suspensions suspensions, MemoryBudget budget, LatticeDatabaseOptions options, EngineTestInputs? inputs)
    {
        _link = link;
        _end = end;
        _applied = end.CaptureStart;
        _forwarder = forwarder;
        _lifecycle = lifecycle;
        _suspensions = suspensions;
        _pending = new PendingRequests(options, lifecycle, clock, budget, inputs);
        _sender = new ChildSender(link, _pending, inputs);
        _replies = new ReplyReceiver(clock, budget, _pending);
        _clock = clock;
        _changes = changes;
        _assembler = new TransactionAssembler(budget.Limit, budget);
        budget.KeepIdle(_assembler.ReturnIdlePieces);
        _silenceTimeout = options.PeerSilenceTimeoutInForce;
        _budget = budget;
        _inputs = inputs;
    }

    // For the inspection of the tests (EngineDatabase.InspectHeld), between two applications: what the
    // changes hold, the pieces of a transaction of several frames and those of a reply.
    public void ReportHeld(List<HeldArray> held)
    {
        _changes.ReportHeld(held);
        _assembler.ReportHeld(held);
        _replies.ReportHeld(held);
    }

    // After a load: applies the transactions after S up to R, which LoadEnd announced
    // (docs/design/milestone-1-engine-contract.md, "Following the master"), and reports what it applied. A
    // failure passes through, and the open of the child fails.
    public async Task<CatchUpReport> CatchUpAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var applied = _changes.AppliedStates;
        var skipped = _changes.SkippedStates;

        _forwarder.Generation = _end.Generation;
        await using var reading = _link.OpenReading(cancellationToken);

        try
        {
            while (_applied < _end.Readiness)
            {
                if (!await ApplyNextAsync(reading, ready: false, cancellationToken).ConfigureAwait(false))
                {
                    throw new LatticeException(LatticeErrorEnum.Unavailable, "The master closed before this child had applied the transactions up to its readiness position.");
                }
            }

            _changes.BuildIndexes();
        }
        catch
        {
            _changes.DropMissingUpdates();
            _budget.KeepIdle(null);
            _assembler.Dispose();
            _changes.ReleaseTransferBacking();
            throw;
        }

        return new CatchUpReport(_end.CaptureStart, _end.Readiness, _end.Roots, Stopwatch.GetElapsedTime(started), _changes.AppliedStates - applied, _changes.SkippedStates - skipped);
    }

    // The writes of the child go to the queue of this connection, before its task has begun (FollowAsync).
    public void AttachWrites() => _forwarder.Attach(_sender);

    // Follows the master once the child is Ready, and forwards the writes of the child through its sender,
    // until the child stops following or closes (docs/design/milestone-1-engine-contract.md, "Following the
    // master"). The task ends after everything of the connection. The child keeps its applied position, and a
    // checked live divergence faults it.
    public async Task FollowAsync(CancellationToken closing)
    {
        // The end of either side of the connection ends the other: the sender cancels it when it ends.
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(closing);
        await using var reading = new ReadProgress(_inputs?.SilenceTime ?? TimeProvider.System, _silenceTimeout, ending.Token,
            _inputs?.BeforeChildSocketRead, _inputs?.BeforeChildReceiveCompletion, _inputs?.BeforeChildReceiveDecision);
        _inputs?.BeforeChildFollowing?.Invoke();
        var sending = _sender.RunAsync(ending);

        try
        {
            Acknowledge();

            var following = true;

            while (following)
            {
                following = await ApplyNextAsync(reading, ready: true, ending.Token).ConfigureAwait(false);
            }

            _pending.Closed();
        }
        catch (Exception failure)
        {
            _pending.RecordLoss(failure);
        }
        finally
        {
            _pause = LatticeStatusReasonEnum.None;
            _replies.Reset();
            _budget.KeepIdle(null);
            _assembler.Dispose();
            _changes.ReleaseTransferBacking();

            // The loss shows before this side ends, so that a master waiting for this child to
            // disconnect finds it.
            _forwarder.Detach();
            _inputs?.AfterMasterLost?.Invoke();
            _pending.End();
            await ending.CancelAsync().ConfigureAwait(false);

            // The master drops what it holds for a child that ends the connection in order, and keeps it
            // for one that comes back.
            if (_lifecycle.Read().RefusesReads)
            {
                _link.Dispose();
            }
            else
            {
                _link.Reset();
            }

            await sending.ConfigureAwait(false);
            await _pending.DisposeTimerAsync().ConfigureAwait(false);
            _link.ReleaseBacking();
        }
    }

    // Receives the next transaction whole and applies it; false, with nothing applied, when the master sent
    // Closed. Once Ready it acknowledges before every read of the socket, also within a transaction
    // (docs/design/milestone-1-engine-contract.md, "Following the master").
    private async Task<bool> ApplyNextAsync(ReadProgress reading, bool ready, CancellationToken cancellationToken)
    {
        ulong sequence = 0;
        uint effectCount = 0;
        ReadOnlySequence<byte> effects = default;
        var received = 0;

        while (true)
        {
            // A buffered frame needs no socket operation to observe cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            if (ready && !_link.Connection.HoldsFrame)
            {
                Acknowledge();
            }

            ReceivedFrame frame;
            try
            {
                frame = await _link.Connection.ReceiveAsync(reading, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) when (ready)
            {
                // No byte was read from the master for PeerSilenceTimeout.
                _pending.ExpireReceive();
                throw;
            }

            if (frame.Kind == FrameKindEnum.Generation)
            {
                if (_assembler.InProgress || _replies.ReplyInProgress || frame.Header.Flags != 0 || frame.CorrelationId != 0
                    || frame.Payload.Length != sizeof(long))
                {
                    throw Protocol.Invalid("An operation generation must arrive as one control frame between messages.");
                }

                var generation = BinaryPrimitives.ReadInt64LittleEndian(frame.Payload.Span);
                if (generation <= _forwarder.Generation)
                {
                    throw Protocol.Invalid("An operation generation did not advance.");
                }

                _forwarder.Generation = generation;
                continue;
            }

            if (frame.Kind == FrameKindEnum.LockReply)
            {
                if (!ready || _replies.ReplyInProgress)
                {
                    throw Protocol.Invalid("A lock reply must follow readiness and cannot split a write reply.");
                }

                _pending.Locks.Receive(LockCodec.ReadReply(frame.Payload.Span, _clock.Leaderships));
                continue;
            }

            if (frame.Kind == FrameKindEnum.Heartbeat)
            {
                if (!ready || _assembler.InProgress || _replies.ReplyInProgress)
                {
                    throw Protocol.Invalid("A heartbeat is valid only after readiness, between whole transactions and replies.");
                }

                continue;
            }

            if (frame.Kind == FrameKindEnum.Closed)
            {
                if (frame.CorrelationId != 0)
                {
                    throw Protocol.Invalid($"The master sent a Closed frame with the correlation id {frame.CorrelationId}; it has none.");
                }

                if (_assembler.InProgress || _replies.ReplyInProgress)
                {
                    throw Protocol.Invalid("The master sent a Closed frame in the middle of a transaction or a reply; it sends it only after whole ones.");
                }

                return false;
            }

            // Before Ready the child has sent no requests, so even a first reply fragment is invalid.
            if (frame.Kind != FrameKindEnum.Transaction && !(ready && frame.Kind == FrameKindEnum.WriteReply))
            {
                throw Protocol.Invalid($"The master sent a {frame.Kind} frame where the stream of its transactions comes.");
            }

            var refused = AcceptFrame(frame, received, out var complete, out sequence, out effectCount, out effects);
            if (refused is { } beforeReady && !ready)
            {
                // Before Ready a frame the child cannot hold ends the open Unavailable (ChildLoad.OpenFailure).
                throw new BudgetRefusedException(beforeReady);
            }

            // Once Ready, a frame the child cannot hold waits for memory, after the idle pieces of the buffer of
            // transactions are returned (docs/design/milestone-1-engine-contract.md, "Assembly", "Capacity").
            var framePause = RetryPause.ForMemory;
            while (refused is { } limit)
            {
                _assembler.ReturnIdlePieces();
                _pause = LatticeStatusReasonEnum.Memory;
                _inputs?.ObserveChildPressure?.Invoke(new ChildPressureSample(sequence, limit, true, received));
                cancellationToken.ThrowIfCancellationRequested();
                var ticket = _budget.BeginRetry();
                try
                {
                    try
                    {
                        refused = AcceptFrame(frame, received, out complete, out sequence, out effectCount, out effects);
                    }
                    finally
                    {
                        _budget.EndRetry();
                    }

                    if (refused is not null)
                    {
                        await WaitForFreeAsync(ticket, ref framePause, cancellationToken).ConfigureAwait(false);
                        refused = AcceptFrame(frame, received, out complete, out sequence, out effectCount, out effects);
                    }
                }
                finally
                {
                    _budget.EndWait();
                }
            }

            if (_pause != LatticeStatusReasonEnum.None)
            {
                _pause = LatticeStatusReasonEnum.None;
            }

            if (frame.Kind == FrameKindEnum.WriteReply)
            {
                continue;
            }

            received++;
            if (complete)
            {
                break;
            }
        }

        if (sequence != _applied + 1)
        {
            throw Protocol.Invalid($"The master sent the transaction {sequence} after {_applied}: a transaction is missing or repeated.");
        }

        // The effects stay where they were received: no frame is received while the suspension lasts.
        await WhileSuspendedAsync(cancellationToken).ConfigureAwait(false);
        var pressure = _changes.Apply(sequence, effects, effectCount, ready, retry: false, cancellationToken);

        // Once Ready, a transaction the child cannot hold waits for memory, after the idle pieces of the buffer of
        // transactions are returned (docs/design/milestone-1-engine-contract.md, "Assembly", "Capacity"). The pressure
        // is observed after the refused attempt gave back what it prepared, before the follower marks itself.
        var pause = RetryPause.ForMemory;
        while (pressure is { } limit)
        {
            _assembler.ReturnIdlePieces();
            _pause = ApplicationPause(limit);
            _inputs?.ObserveChildPressure?.Invoke(new ChildPressureSample(sequence, limit, false, received));
            cancellationToken.ThrowIfCancellationRequested();
            var ticket = _budget.BeginRetry();
            try
            {
                try
                {
                    pressure = _changes.Apply(sequence, effects, effectCount, ready: true, retry: true, cancellationToken);
                }
                finally
                {
                    _budget.EndRetry();
                }

                if (pressure is { } retryLimit)
                {
                    // The retry may have freed enough memory to reach a different limit.
                    _pause = ApplicationPause(retryLimit);
                    await WaitForFreeAsync(ticket, ref pause, cancellationToken).ConfigureAwait(false);
                    pressure = _changes.Apply(sequence, effects, effectCount, ready: true, retry: true, cancellationToken);
                }
            }
            finally
            {
                _budget.EndWait();
            }
        }

        _pause = LatticeStatusReasonEnum.None;
        _assembler.Reset();
        _applied = sequence;
        _clock.Wake();

        return true;
    }

    private static LatticeStatusReasonEnum ApplicationPause(LatticeLimitEnum limit) =>
        limit == LatticeLimitEnum.RootSlots ? LatticeStatusReasonEnum.RootSlots : LatticeStatusReasonEnum.Memory;

    // A reply may come between two frames of a transaction. It uses the same wait for a refused
    // frame, without advancing the transaction assembler or its count of received frames.
    private LatticeLimitEnum? AcceptFrame(in ReceivedFrame frame, int received, out bool complete, out ulong sequence,
        out uint effectCount, out ReadOnlySequence<byte> effects)
    {
        if (frame.Kind == FrameKindEnum.WriteReply)
        {
            complete = false;
            sequence = 0;
            effectCount = 0;
            effects = default;
            return _replies.Receive(frame, _applied);
        }

        return _assembler.Accept(frame, out complete, out sequence, out effectCount, out effects, _inputs?.BeforeChildTransactionFrame,
            received, _applied + 1);
    }

    // Waits until memory is freed after the ticket, or the close, or at most the retry pause: the test
    // input when it is given, otherwise the paced pause of a wait for memory (Replication.RetryPause).
    private Task WaitForFreeAsync(long ticket, ref RetryPause pause, CancellationToken cancellationToken)
    {
        var pace = _inputs?.ChildRetryPause ?? pause.Next();
        return WaitForFreeAsync(_budget.WhenFreedAfter(ticket), pace, cancellationToken);
    }

    private static async Task WaitForFreeAsync(Task freed, TimeSpan pace, CancellationToken cancellationToken)
    {
        try
        {
            await freed.WaitAsync(pace, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The pause passed: the next attempt is due.
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    // Completes at once when no suspension is held, otherwise when the last one ends.
    private Task WhileSuspendedAsync(CancellationToken cancellationToken)
    {
        var waiting = _suspensions.WhenNone().WaitAsync(cancellationToken);
        if (!waiting.IsCompleted)
        {
            _inputs?.AfterChildApplicationSuspended?.Invoke();
        }

        return waiting;
    }

    // Tells the sender what the child has applied; the sender tells the master unless it has told it
    // already.
    private void Acknowledge() => _sender.Acknowledge(_applied);
}
