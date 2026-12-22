using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.ReplyNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.Breaker;

// The close of a master that owes replies to a peer that reads nothing ends once SlowPeerTimeout has passed for the
// drain of its connections (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance"), whether the
// budget charges the replies, holds one uncharged, or deletes wait for the room of their result.
public sealed class CloseWithRepliesProbes
{
    // Status requests whose replies go beyond what the sockets take, so that with room in the budget the replies it
    // charges wait for the peer.
    private static readonly int Requests = FramesBeyondTheBuffers(ShortestStatusReplyFrame, 64 * 1024);

    [Theory]
    [InlineData(64 * 1024, false)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    public async Task A_close_while_replies_wait_for_a_peer_that_reads_nothing_ends_within_SlowPeerTimeout(int room, bool deletes)
    {
        await using var nodes = await OpenAsync();
        var taken = nodes.Accepted;
        using var left = LoadRoom.Leave(nodes.Master, room);
        var requests = deletes ? 256 : Requests;
        var flood = PeerFlood.SendAsync(nodes.Peer, requests, (id, sequence) => PeerFlood.Fresh(nodes.Peer, deletes
            ? ForwardPayload.Request(ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf($"absent {id}"), [])
            : [ForwardPayload.Status], id, sequence));
        await PeerFlood.SettledAsync(nodes, taken, requests);

        // The close begins while a send of the master waits for the peer; the deletes pause the reading without one.
        if (!deletes)
        {
            await nodes.SendWaitsAsync();
        }

        // Real time passes only for the work between two waits on the clocks of the test.
        var close = nodes.Master.CloseAsync().AsTask();
        await Task.WhenAny(close, Task.Delay(TimeSpan.FromMilliseconds(100)));
        Assert.False(close.IsCompleted, "The close ended before the clocks moved, while the master owed the peer what it could not send.");
        for (var quarter = 0; quarter < 8 && !close.IsCompleted; quarter++)
        {
            nodes.Advance(SlowPeerTimeout / 4);
            await Task.WhenAny(close, Task.Delay(TimeSpan.FromMilliseconds(100)));
        }

        await close.WaitAsync(TestWait.Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, nodes.Master.State);
        Assert.Equal(0, ConnectionProbe.Count(nodes.Master));
        nodes.Peer.Dispose();
        await flood.WaitAsync(TestWait.Bound);
    }
}
