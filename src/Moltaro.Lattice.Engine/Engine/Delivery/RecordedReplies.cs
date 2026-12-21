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
// transaction and is recorded outside the lock of the writes, before the write leaves the barrier of the close
// (Writes.ForwardedOrigin.Refuse), or by the receiver for a request it refuses itself; its record wakes the
// senders, since no publication will. So once the barrier of a closing master has drained, every reply of
// a write it admitted is recorded, and the sender sends them before the frame Closed
// (Children.ChildConnection).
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

    // The uncharged replies recorded and not sent, and the signal of the receiver that waits for them.
    private int _uncharged;

    private TaskCompletionSource? _charged;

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

    // The charge of the reply of a request whose updates carry the count of commands given: its place, and an outcome
    // of one bit for each command.
    public static long ChargeOf(int commands) =>
        commands == 0 ? PlaceBytes : PlaceBytes + MemoryBudget.ArrayBytes<byte>((int)((commands + 7L) / 8));

    // For the receiver: completed once no uncharged reply waits to be sent.
    public Task WhenCharged()
    {
        lock (_gate)
        {
            if (_uncharged == 0)
            {
                return Task.CompletedTask;
            }

            _charged ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _charged.Task;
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
        tail.Wake();
    }

    // Resolve the ID as the sender prepares the reply. A slow connection
    // must not accumulate one copy of all command results per query.
    public void Observe(ulong correlationId, LatticeOperationId id)
    {
        var charge = budget.TryReserveWithinLimit(PlaceBytes) ? PlaceBytes : 0;
        Record(new RecordedReply(correlationId, charge, default, null, null, StatusId: id));
        tail.Wake();
    }

    // From any thread outside the lock of the writes: the write of the correlation id was refused, with the
    // identity of the unique index the refusal names, if it names one, and the senders are woken, since no
    // publication does it.
    public void Refuse(ulong correlationId, long charge, LatticeException refusal, int? indexId)
    {
        Record(new RecordedReply(correlationId, charge, default, refusal, indexId));
        tail.Wake();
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

        TaskCompletionSource? charged = null;
        lock (_gate)
        {
            _uncharged--;
            if (_uncharged == 0)
            {
                charged = _charged;
                _charged = null;
            }
        }

        charged?.TrySetResult();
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

    private void Record(in RecordedReply reply)
    {
        lock (_gate)
        {
            if (reply.Charge == 0)
            {
                _uncharged++;
            }

            if (!_ended)
            {
                _queue.Enqueue(reply);
                return;
            }
        }

        Release(reply);
    }
}
