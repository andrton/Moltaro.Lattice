using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Delivery;

// The replies a master owes one child for the writes it forwarded, recorded until the sender of that
// child's connection sends them (Children.ChildConnection). Each connection has its own.
//
// The order that matters. The success of a forwarded write is recorded in the hold of the lock of the
// writes that publishes it, before its transaction is appended to the tail (Writes.WriteExecutor), and the
// sender sends every reply recorded before it frames its next transaction, which it looks for only after
// it has read that the transaction is there. DeliveryTail publishes the completed sequence with release
// semantics. A sender that sees it with an acquire read sees the reply as well. A refusal belongs to no
// transaction and is recorded outside the lock of the writes, or by the receiver for a request it refuses
// itself; its record wakes the senders, since no publication will. A write lets go of its registration with the
// connection once its reply is recorded (Writes.ForwardedOrigin), so when a master ends and none is registered any
// more, every reply is here, and the sender sends them before the frame Closed (Children.ChildConnection.FinishAsync).
//
// Any thread can record a reply, including the publishing thread under the lock of the writes. The sender of
// this connection takes them to send; the thread that ends the connection takes those left and drops them
// (End). The lock of the queue is the last one taken (EngineDatabase, "The order of the locks").
internal sealed class RecordedReplies(DeliveryTail tail, MemoryBudget budget)
{
    // Two places of the queue, which doubles as it grows.
    private static readonly long PlaceBytes = 2L * Unsafe.SizeOf<RecordedReply>();

    private readonly Lock _gate = new();

    private readonly Queue<RecordedReply> _queue = [];

    // The uncharged replies, each from Owe until it is sent: those whose request has no outcome yet, and those recorded.
    private readonly Pending _unanswered = new();

    private readonly Pending _unsent = new();

    private bool _ended;

    // Whether a reply waits to be sent.
    public bool HasReplies
    {
        get
        {
            lock (_gate)
            {
                if (_queue.Count != 0)
                {
                    return true;
                }
            }

            return Locks?.Count > 0;
        }
    }

    public LockReplies? Locks { get; init; }

    // Ends the connection at once, outside the lock of the writes: what is left when a reply cannot be recorded.
    public Action? Reset { get; init; }

    // For the tests of the engine: EngineTestInputs.BeforeReplyRecord.
    public Action? BeforeRecord { get; init; }

    // For the tests of the engine: EngineTestInputs.BeforeReplyWake.
    public Action? BeforeWake { get; init; }

    // The charge of the reply of a request whose updates carry the count of commands given: its place, and an outcome
    // of one bit for each command.
    public static long ChargeOf(int commands) =>
        commands == 0 ? PlaceBytes : PlaceBytes + MemoryBudget.ArrayBytes<byte>((int)((commands + 7L) / 8));

    // The receiver took a request whose reply the budget holds nothing for. The reply counts from here until it is sent,
    // however long the request takes to have one; it is recorded with a charge of 0.
    public void Owe()
    {
        lock (_gate)
        {
            _unanswered.Add();
        }
    }

    // For the receiver: whether an uncharged reply is owed.
    public bool OwesUncharged
    {
        get
        {
            lock (_gate)
            {
                return !_unanswered.IsNone || !_unsent.IsNone;
            }
        }
    }

    // For the receiver: completed once every request taken without a charge for its reply has that reply recorded.
    public Task WhenAnswered()
    {
        lock (_gate)
        {
            return _unanswered.WhenNone();
        }
    }

    // For the receiver: completed once no uncharged reply recorded waits to be sent.
    public Task WhenSent()
    {
        lock (_gate)
        {
            return _unsent.WhenNone();
        }
    }

    // In the hold of the lock of the writes that publishes the write, before its transaction is appended
    // to the tail: the write of the correlation id succeeded with the result. The publication wakes the
    // senders after the hold.
    public void Succeed(ulong correlationId, long charge, in LatticeWriteResult result, in UpdateBitmap updates = default) =>
        Record(new RecordedReply(correlationId, charge, result, null, null, updates));

    // Neither a replay nor a status reply publishes a transaction to wake the sender.
    public void Replay(ulong correlationId, long charge, in LatticeWriteResult result, in UpdateBitmap updates)
    {
        Record(new RecordedReply(correlationId, charge, result, null, null, updates, Replay: true));
        Wake();
    }

    // Resolve the ID as the sender prepares the reply. A slow connection
    // must not accumulate one copy of all command results per query.
    public void Observe(ulong correlationId, LatticeOperationId id)
    {
        var charge = budget.TryReserveWithinLimit(PlaceBytes) ? PlaceBytes : 0;
        if (charge == 0)
        {
            Owe();
        }

        Record(new RecordedReply(correlationId, charge, default, null, null, StatusId: id));
        Wake();
    }

    // From any thread outside the lock of the writes: the write of the correlation id was refused, with the
    // identity of the unique index the refusal names, if it names one, and the senders are woken, since no
    // publication does it.
    public void Refuse(ulong correlationId, long charge, LatticeException refusal, int? indexId)
    {
        Record(new RecordedReply(correlationId, charge, default, refusal, indexId));
        Wake();
    }

    // For the sender: the next reply to send, in the order of their records. The sender releases it once the reply is
    // among its frames to send.
    public bool TryTake(out RecordedReply reply)
    {
        lock (_gate)
        {
            if (!_queue.TryDequeue(out reply))
            {
                return false;
            }

            LockBudget.Trim(_queue);
            return true;
        }
    }

    public void Release(in RecordedReply reply)
    {
        if (reply.Charge != 0)
        {
            budget.Release(reply.Charge);
            return;
        }

        lock (_gate)
        {
            _unsent.Remove();
        }
    }

    // No reply is sent any more: those recorded let go of their charge, and so does every later one at once.
    public void End()
    {
        lock (_gate)
        {
            _ended = true;
        }

        while (TryTake(out var reply))
        {
            Release(reply);
        }
    }

    private void Wake()
    {
        BeforeWake?.Invoke();
        tail.Wake();
    }

    private void Record(in RecordedReply reply)
    {
        bool ended;
        lock (_gate)
        {
            ended = _ended;
            if (!ended)
            {
                BeforeRecord?.Invoke();
                _queue.Enqueue(reply);
            }

            // Last: a reply that the queue could not take is still owed, and another is recorded in its place.
            if (reply.Charge == 0)
            {
                _unsent.Add();
                _unanswered.Remove();
            }
        }

        if (ended)
        {
            Release(reply);
        }
    }

    // Under the lock of the queue: a count, and the signal of the receiver that waits until it is zero.
    private sealed class Pending
    {
        private int _count;

        private TaskCompletionSource? _none;

        public bool IsNone => _count == 0;

        public void Add() => _count++;

        public void Remove()
        {
            _count--;
            if (_count == 0)
            {
                _none?.TrySetResult();
                _none = null;
            }
        }

        // What waits goes on outside the lock.
        public Task WhenNone()
        {
            if (_count == 0)
            {
                return Task.CompletedTask;
            }

            _none ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _none.Task;
        }
    }
}
