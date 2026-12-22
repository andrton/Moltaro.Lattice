using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.ReplyNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.Breaker;

// StatusFloodTests for the other kinds of request: a peer floods the master with one kind and reads nothing. The
// replies the master holds are those its budget charges, those in its buffer of frames to send and one it cannot
// charge, and once the connection has ended nothing of them stays charged.
public sealed class RequestFloodProbes
{
    // The shortest body of a reply: its kind, its position and Changed (ForwardPayload).
    private const int ShortestReply = 1 + 8 + 8 + 1;

    // Replies beyond what the sockets take, so that a send of the master waits; a reply is at least a frame of the
    // shortest body.
    private static readonly int Flood =
        FramesBeyondTheBuffers(WireFrame.HeaderSize + ShortestReply + Protocol.CheckSize, 128 * 1024);

    private const byte RefusedInsert = ForwardPayload.Insert;
    private const byte Upsert = ForwardPayload.Upsert;
    private const byte Batch = ForwardPayload.Batch;
    private const byte Repeated = byte.MaxValue;

    [Theory]
    [InlineData(RefusedInsert)]
    [InlineData(Upsert)]
    [InlineData(Batch)]
    [InlineData(Repeated)]
    public async Task A_peer_that_floods_one_kind_of_request_and_reads_nothing_holds_the_master_to_its_budget_and_is_ended_at_SlowPeerTimeout(byte kind)
    {
        const int Room = 64 * 1024;
        const long Bound = ((Room + Protocol.AppliedAndMaxFrame) / ShortestReply) + 1;
        await using var nodes = await OpenAsync();
        var peer = nodes.Peer;
        var body = kind switch
        {
            RefusedInsert => ForwardPayload.Request(ForwardPayload.Insert, MarkedRoot.TypeId, ForwardPayload.KeyOf("code"), peer.Root),
            Batch => ForwardPayload.BatchRequest([(ForwardPayload.Upsert, MarkedRoot.TypeId, ForwardPayload.KeyOf("code"), peer.Root)]),
            _ => peer.UpsertOfCode(),
        };
        var first = PeerFlood.Fresh(peer, body, 1, peer.Peer.NextStreamSequence);
        var taken = nodes.Accepted;
        using var left = LoadRoom.Leave(nodes.Master, Room);

        var flood = PeerFlood.SendAsync(peer, Flood, (id, sequence) =>
            kind == Repeated ? PeerFlood.Repeat(first, id, sequence) : PeerFlood.Fresh(peer, body, id, sequence));
        await PeerFlood.SettledAsync(nodes, taken, Flood);
        Assert.True(nodes.Held <= Bound, $"The master held {nodes.Held} replies of a peer that reads nothing; {Bound} fit.");

        // The pause counts only while a send waits, and a piece that waits gives its request up at half of SlowPeerTimeout,
        // so that the reading moves on by single requests: each quarter waits for the same send to wait at ten looks. The
        // count reaches SlowPeerTimeout at the fourth quarter and not before.
        for (var quarter = 1; quarter <= 4; quarter++)
        {
            var waits = nodes.SendWaits();
            await new FloodWatch(nodes, taken).HoldsAsync(() => Ended(nodes) || waits(),
                $"In the quarter {quarter}, the reading of the master did not pause behind a send that waits.");
            Assert.False(Ended(nodes), $"The connection of the peer ended in the quarter {quarter}, before SlowPeerTimeout.");
            Assert.True(nodes.Held <= Bound, $"The master held {nodes.Held} replies of a peer that reads nothing; {Bound} fit.");
            nodes.Advance(SlowPeerTimeout / 4);
        }

        // The clocks stay: the end comes at SlowPeerTimeout or not at all.
        await peer.Peer.EndedInOrderAsync().WaitAsync(TestWait.Bound);
        await flood.WaitAsync(TestWait.Bound);
        await Eventually.HoldsAsync(() => Ended(nodes), "The connection of the peer did not end.");
        left.Dispose();
        await nodes.BackToUnconnectedAsync();
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);
    }

    private static bool Ended(ReplyNodes nodes) => Turns.Breaker.ConnectionProbe.Count(nodes.Master) == 0;
}
