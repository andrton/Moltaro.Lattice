using System.Buffers;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Forwarding;

// Only the follower assembles and validates replies. Its buffers must remain
// available even if a deadline ends every caller while a reply is being decoded.
// PendingRequests decides whether a complete answer can still be accepted.
internal sealed class ReplyReceiver(PositionClock clock, MemoryBudget budget, PendingRequests pending)
{
    private readonly MessageAssembler _replies = new(budget);

    public void ReportHeld(List<HeldArray> held) => _replies.ReportHeld(held);

    public void Reset() => _replies.Reset();

    // For the tests of the engine: whether a reply is still charged, which can be after it has ended its call.
    public bool HoldsReply => _replies.HoldsCharge;

    // Whether a reply is being put together: its next frame is still to come.
    public bool ReplyInProgress => _replies.InProgress;

    // For the follower: a WriteReply frame (see the class), received when the child has applied the
    // sequence given. A refusal leaves this frame to be tried again. A whole reply is decoded before
    // the next receive because a reply of one frame borrows the connection buffer.
    public LatticeLimitEnum? Receive(in ReceivedFrame frame, ulong applied)
    {
        var pieceBytes = _replies.PieceBytesOf(frame, long.MaxValue, out _);
        if (pieceBytes != 0 && !budget.TryReserve(pieceBytes))
        {
            return LatticeLimitEnum.Memory;
        }

        var step = _replies.Accept(frame, long.MaxValue, pieceBytes, giveUp: false, out var correlationId, out var body);
        if (step == MessageStepEnum.Partial)
        {
            return null;
        }

        try
        {
            Answer(correlationId, body, applied);
            return null;
        }
        finally
        {
            _replies.ReleaseCharge();
        }
    }

    // The call the whole reply answers gets it, read out of its pieces.
    private void Answer(ulong correlationId, ReadOnlySequence<byte> body, ulong applied)
    {
        if (correlationId == 0)
        {
            throw Protocol.Invalid("The master sent a reply with the correlation id 0, which no request has.");
        }

        var call = pending.Find(correlationId);
        if (call is null)
        {
            throw Protocol.Invalid($"The master replied to the request {correlationId}, which this child has not sent or has had its reply for.");
        }

        var reply = ForwardEncoding.ReadReply(body, clock.Leaderships, call.OperationId, call.IsStatus, call.CommandCount, call.OnlyUpdates);
        if (reply.Result is { } result)
        {
            if (result.Position.History != clock.History)
            {
                throw Protocol.Invalid($"The master replied with the position {result.Position}, of another history than this child's.");
            }

            if (result.Position.Sequence == 0 || (!reply.Replay && result.Position.Sequence <= applied))
            {
                throw Protocol.Invalid($"The master replied with the position {result.Position}, invalid for this reply at the applied sequence {applied}.");
            }
        }

        // Before the call leaves the table: a refusal that names a unique index its entity type does not
        // declare is not valid, and so is one of a batch that names a member beyond it, or no member for its
        // unique index (ForwardedCall.Resolve); the call then ends with the connection, as every call without a
        // reply.
        pending.Answer(call, reply, call.Resolve(reply));
    }
}
