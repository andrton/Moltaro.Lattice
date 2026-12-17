using Moltaro.Lattice.Replication.Locks;

namespace Moltaro.Lattice.Engine.Locks;

// The connection gate orders the reply against deadline checks.
// Notification may be delayed without changing the outcome.
internal sealed class LockExchange(LockRequest request, TimeProvider time, TimeSpan slowPeerTimeout)
{
    private readonly long _started = time.GetTimestamp();
    private readonly TimeSpan _limit = request.Timeout + slowPeerTimeout;
    private readonly bool _cleanup = request.Kind != LockRequestKindEnum.Acquire;

    public ulong Id { get; } = request.Id;
    public TimeSpan Remaining => _limit - time.GetElapsedTime(_started);
    public TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public LockReply? Reply { get; private set; }

    public bool Receive(LockReply reply)
    {
        // Cancellation can cross a grant, a refusal or a second acknowledgement.
        if (Reply.HasValue || _cleanup != (reply.Kind == LockReplyKindEnum.Retired))
        {
            return false;
        }

        if (Remaining > TimeSpan.Zero)
        {
            Reply = reply;
        }
        else if (reply.Kind is LockReplyKindEnum.Busy or LockReplyKindEnum.Unavailable)
        {
            // A late refusal proves there is no grant to clean up. It cannot
            // establish timely contention for a try.
            Reply = new LockReply(LockReplyKindEnum.Unavailable, Id);
        }

        return true;
    }
}
