using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.TestSupport;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// At a full budget a status request is answered in place, its reply not charged, and the master owes one such reply
// at a time: it reads no request after it until the reply is sent. The sender is held before it takes the reply.
public sealed class UnchargedReplyTests
{
    [Fact(Skip = NotBuiltYet.Reason)]
    public async Task At_a_full_budget_the_master_reads_no_request_after_a_status_request_until_its_reply_is_sent()
    {
        using var drain = new HeldEngineCallback();
        await using var nodes = await ReplyNodes.OpenAsync(beforeReplyDrain: async _ => await drain.HoldAsync());
        var taken = nodes.Accepted;
        using var left = LoadRoom.Leave(nodes.Master, 0);

        try
        {
            await nodes.SendStatusRequestsAsync(1, 3);
            await drain.ReachedAsync();
            await Eventually.HoldsAsync(() => nodes.Accepted - taken == 3 || nodes.Paused,
                "The master neither paused its reading nor took the three status requests.");
            Assert.Equal(1, nodes.Accepted - taken);
        }
        finally
        {
            drain.Release();
        }

        var frames = await nodes.Peer.Peer.ReceiveUntilAsync(frame => ReplyNodes.EndsTheReply(frame, 3));
        Assert.Equal([1UL, 2UL, 3UL], frames.Where(frame => frame.Kind == ForwardPayload.WriteReply && frame.EndsABody).Select(frame => frame.CorrelationId));
        Assert.Equal(3, nodes.Accepted - taken);
    }
}
