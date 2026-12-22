using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Writes;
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
        LoopbackLink.FramesBeyondTheBuffers(WireFrame.HeaderSize + ShortestReply + Protocol.CheckSize, 128 * 1024);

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
        var ring = RetiredRingBytes(nodes.Master.InspectHeld());
        using var left = LoadRoom.Leave(nodes.Master, Room);

        var flood = PeerFlood.SendAsync(peer, Flood, (id, sequence) =>
            kind == Repeated ? PeerFlood.Repeat(first, id, sequence) : PeerFlood.Fresh(peer, body, id, sequence));
        await PeerFlood.SettledAsync(nodes, taken, Flood);
        Assert.True(nodes.Held <= Bound, $"The master held {nodes.Held} replies of a peer that reads nothing; {Bound} fit.");

        // A piece that waits gives its request up at half of SlowPeerTimeout, so the reading moves on by single requests.
        for (var quarter = 0; quarter < 8 && !Ended(nodes); quarter++)
        {
            await new FloodWatch(nodes, taken).HoldsAsync(() => Ended(nodes) || Turns.Breaker.ConnectionProbe.AnyPauseGrows(nodes.Master),
                $"In the quarter {quarter + 1}, the reading of the master neither paused behind a send that waits nor ended.");
            Assert.True(nodes.Held <= Bound, $"The master held {nodes.Held} replies of a peer that reads nothing; {Bound} fit.");
            nodes.Advance(SlowPeerTimeout / 4);
        }

        await peer.Peer.EndedInOrderAsync().WaitAsync(TestWait.Bound);
        await flood.WaitAsync(TestWait.Bound);
        await Eventually.HoldsAsync(() => Ended(nodes), "The connection of the peer did not end.");
        left.Dispose();
        await BackToUnconnectedAsync(nodes, ring);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);
    }

    private static bool Ended(ReplyNodes nodes) => Turns.Breaker.ConnectionProbe.Count(nodes.Master) == 0;

    // Once the connection has ended, the master charges what it did before the peer connected, beside the growth of the
    // ring of what is retired, which keeps the length of its peak while it is empty (Engine.Protection.RetiredMemory).
    // The clocks move past OperationRetention and maintenance retires the outcomes of the flood: that states that they
    // go, where counting them in from the table of outcomes would accept whatever it holds.
    private static Task BackToUnconnectedAsync(ReplyNodes nodes, long ringBefore)
    {
        nodes.Advance(OperationRetention + (2 * WriteCoordinator.GenerationDuration));
        HeldMemory held = default;

        // A turn retires at most a page of outcomes (OperationReceipts).
        return Eventually.HoldsAsync(
            () =>
            {
                nodes.Master.TryRunMaintenanceTurn();
                held = nodes.Master.InspectHeld();
                return held.Charged == nodes.Unconnected + RetiredRingBytes(held) - ringBefore;
            },
            () => $"The master charged {held.Charged} bytes once the connection had ended and the outcomes of the flood were retired, where it "
                + $"charged {nodes.Unconnected} before the peer connected and the ring of what is retired grew by {RetiredRingBytes(held) - ringBefore}.");
    }

    private static long RetiredRingBytes(HeldMemory held) =>
        held.Arrays.Where(array => array.Owner == "RetiredQueue").Sum(HeldInventory.ArrayBytes);
}
