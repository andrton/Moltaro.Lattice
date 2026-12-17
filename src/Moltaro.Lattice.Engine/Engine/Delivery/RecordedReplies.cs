using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Replication.Forwarding;

namespace Moltaro.Lattice.Engine.Delivery;

// The replies a master owes one child for the writes it forwarded, recorded until the sender of that
// child's connection sends them (Children.ChildConnection). Each connection has its own.
//
// The order that matters. The success of a forwarded write is recorded in the hold of the lock of the
// writes that publishes it, before its transaction is appended to the tail (Writes.WriteExecutor), and the
// sender sends every reply recorded before it frames its next transaction, which it looks for only after
// it has read that the transaction is there. DeliveryTail publishes the completed sequence with release
// semantics. A sender that sees it with an acquire read sees the reply as well. A refusal belongs to no
// transaction and is
// recorded outside the lock of the writes, before the write leaves the barrier of the close
// (Writes.ForwardedOrigin.Refuse), or by the receiver for a request it refuses itself; its record wakes the
// senders, since no publication will. So once the barrier of a closing master has drained, every reply of
// a write it admitted is recorded, and the sender sends them before the frame Closed
// (Children.ChildConnection).
//
// Any thread can record a reply, including the publishing thread under the lock of the writes.
// Only the sender of this connection takes replies from the queue.
internal sealed class RecordedReplies
{
    private readonly ConcurrentQueue<RecordedReply> _replies = new();

    private readonly DeliveryTail _tail;

    public RecordedReplies(DeliveryTail tail)
    {
        _tail = tail;
    }

    // Whether a reply waits to be sent.
    public bool HasReplies => !_replies.IsEmpty || Locks?.Count > 0;

    public LockReplies? Locks { get; init; }

    // In the hold of the lock of the writes that publishes the write, before its transaction is appended
    // to the tail: the write of the correlation id succeeded with the result. The publication wakes the
    // senders after the hold.
    public void Succeed(ulong correlationId, in LatticeWriteResult result, in UpdateBitmap updates = default) =>
        _replies.Enqueue(new RecordedReply(correlationId, result, null, null, updates));

    // Neither a replay nor a status reply publishes a transaction to wake the sender.
    public void Replay(ulong correlationId, in LatticeWriteResult result, in UpdateBitmap updates)
    {
        _replies.Enqueue(new RecordedReply(correlationId, result, null, null, updates, Replay: true));
        _tail.Wake();
    }

    // Resolve the ID as the sender prepares the reply. A slow connection
    // must not accumulate one copy of all command results per query.
    public void Observe(ulong correlationId, LatticeOperationId id)
    {
        _replies.Enqueue(new RecordedReply(correlationId, default, null, null, StatusId: id));
        _tail.Wake();
    }

    // From any thread outside the lock of the writes: the write of the correlation id was refused, with the
    // identity of the unique index the refusal names, if it names one, and the senders are woken, since no
    // publication does it.
    public void Refuse(ulong correlationId, LatticeException refusal, int? indexId)
    {
        _replies.Enqueue(new RecordedReply(correlationId, default, refusal, indexId));
        _tail.Wake();
    }

    // For the sender: the next reply to send, in the order of their records.
    public bool TryTake(out RecordedReply reply) => _replies.TryDequeue(out reply);
}
