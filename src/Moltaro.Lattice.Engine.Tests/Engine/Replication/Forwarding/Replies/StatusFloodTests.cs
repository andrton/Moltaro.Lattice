using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.ReplyNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// A peer floods status requests and reads nothing, then a trickle. The replies the master owes it stay within what
// its budget holds, beside what the two sockets take, and the connection ends at SlowPeerTimeout from the start of
// the pause of the reading, though the trickle lets each send of the master go on. No share of the budget is kept
// per connection (Q101): the peer holds it until it is ended, and the charge of what it was owed goes with it.
public sealed class StatusFloodTests
{
    // What the sockets of the connection take of the replies while the peer reads nothing: the peer's receive buffer
    // and the master's send buffer, which grows up to 4 MiB on Linux (LoopbackLink.ReceiveBuffer).
    private const long SocketsHold = LoopbackLink.ReceiveBuffer + (4L << 20);

    // A room of 64 KiB charges the replies; a room of none answers each in place, uncharged.
    [Theory(Skip = NotBuiltYet.Reason)]
    [InlineData(64 * 1024)]
    [InlineData(0)]
    public async Task A_peer_that_floods_status_requests_and_reads_a_trickle_holds_the_master_to_its_budget_and_is_ended_at_SlowPeerTimeout_from_the_start_of_the_pause(int room)
    {
        await using var nodes = await OpenAsync();
        var replySize = await nodes.ReplySizeAsync(1);
        var taken = nodes.Accepted;
        using var left = LoadRoom.Leave(nodes.Master, room);
        var full = nodes.Master.Budget.Charged;
        var owed = (room + nodes.Master.Budget.Headroom + SocketsHold + Protocol.AppliedAndMaxFrame) / replySize + 2;

        var flood = nodes.FloodAsync(2, 2 * owed);
        await Eventually.HoldsAsync(() => nodes.Accepted - taken > owed || nodes.Paused,
            "The master neither paused its reading nor took more status requests than its budget and the sockets hold replies.");
        Assert.True(nodes.Accepted - taken <= owed,
            $"The master took {nodes.Accepted - taken} status requests from a peer that reads nothing; its budget and the sockets hold {owed} replies.");

        // The trickle: a receive buffer of the peer at each quarter of SlowPeerTimeout.
        var read = 0L;
        for (var quarter = 1; quarter < 4; quarter++)
        {
            nodes.Advance(SlowPeerTimeout / 4);
            var bytes = 0L;
            await nodes.Peer.Peer.ReceiveUntilAsync(frame => (bytes += frame.Bytes.Length) >= LoopbackLink.ReceiveBuffer);
            read += bytes;
            Assert.True(nodes.Accepted - taken <= owed + (read / replySize),
                $"The master took {nodes.Accepted - taken} status requests; its budget and the sockets hold {owed} replies, and the peer read {read / replySize}.");
        }

        nodes.Advance(SlowPeerTimeout / 4);
        await nodes.Peer.Peer.EndedInOrderAsync();
        await flood.WaitAsync(TestWait.Bound);

        await Eventually.HoldsAsync(() => nodes.Master.Budget.Charged <= full, "The master kept the charge of replies it never sent.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);
    }
}
