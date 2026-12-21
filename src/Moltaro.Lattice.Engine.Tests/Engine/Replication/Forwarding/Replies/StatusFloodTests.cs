using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.ReplyNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// A peer floods status requests and reads nothing, then a trickle. The replies the master holds are those its budget
// charges, those in its buffer of frames to send and one it cannot charge, and the connection ends at SlowPeerTimeout
// from the start of the pause of the reading, though the trickle lets each send of the master go on. No share of the
// budget is kept per connection (Q101): the peer holds it until it is ended, and the charge of what it was owed goes.
// The clocks move only while a send of the master waits for the peer and its reading pauses: before that the peer has
// read all it was sent, and must not be ended (FastReaderTests).
public sealed class StatusFloodTests
{
    // More requests than the master and the sockets together take while the peer reads nothing, so that a master
    // that holds every reply it owes holds more than its bound; the flood ends with the connection.
    private const long Flood = 1L << 20;

    // A room of 64 KiB charges the replies; a room of none answers each in place, uncharged.
    [Theory]
    [InlineData(64 * 1024)]
    [InlineData(0)]
    public async Task A_peer_that_floods_status_requests_and_reads_a_trickle_holds_the_master_to_its_budget_and_is_ended_at_SlowPeerTimeout_from_the_start_of_the_pause(int room)
    {
        await using var nodes = await OpenAsync();
        // The charge of a reply is at least its body.
        var replyBody = await nodes.ReplyBodyAsync(1);
        using var left = LoadRoom.Leave(nodes.Master, room);
        var full = nodes.Master.Budget.Charged;
        var bound = ((room + Protocol.AppliedAndMaxFrame) / replyBody) + 1;

        var flood = nodes.FloodAsync(2, Flood);
        await Eventually.HoldsAsync(() => nodes.Held > bound || nodes.Paused,
            "The master neither paused its reading nor held more replies than its budget, its buffer of frames and one more.");
        Assert.True(nodes.Held <= bound,
            $"The master held {nodes.Held} replies of a peer that reads nothing; its budget, its buffer of frames and one more hold {bound}.");

        // The trickle: a receive buffer of the peer at each quarter of SlowPeerTimeout.
        for (var quarter = 1; quarter < 4; quarter++)
        {
            await nodes.SendWaitsAsync();
            nodes.Advance(SlowPeerTimeout / 4);
            var bytes = 0L;
            await nodes.Peer.Peer.ReceiveUntilAsync(frame => (bytes += frame.Bytes.Length) >= LoopbackLink.ReceiveBuffer);
            Assert.True(nodes.Held <= bound,
                $"The master held {nodes.Held} replies of a peer that reads a trickle; its budget, its buffer of frames and one more hold {bound}.");
        }

        await nodes.SendWaitsAsync();
        nodes.Advance(SlowPeerTimeout / 4);
        await nodes.Peer.Peer.EndedInOrderAsync();
        await flood.WaitAsync(TestWait.Bound);

        await Eventually.HoldsAsync(() => nodes.Master.Budget.Charged <= full, "The master kept the charge of replies it never sent.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);
    }
}
