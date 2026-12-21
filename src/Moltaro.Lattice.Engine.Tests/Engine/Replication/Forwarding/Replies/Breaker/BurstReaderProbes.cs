using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.ReplyNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.Breaker;

// A peer that reads in bursts (docs/design/milestone-1-engine-contract.md, "A pause of the reading"): the count grows
// while the peer reads nothing and the reading of the master pauses, and falls once it has read all it was sent. The
// clocks move only in one of these two states, so the count is known at each step.
public sealed class BurstReaderProbes
{
    // The shortest body of a reply to a status request: its kind, the operation ID and the state (ForwardEncoding.WriteStatus).
    private const int ShortestStatusReply = 1 + ForwardEncoding.IdLength + 1;

    // Replies beyond what the sockets take (LoopbackLink.FramesBeyondTheBuffers), so that each burst begins with a send that waits.
    private static readonly int PerBurst =
        LoopbackLink.FramesBeyondTheBuffers(WireFrame.HeaderSize + ShortestStatusReply + Protocol.CheckSize, 8 * 1024);

    private static readonly TimeSpan Eighth = SlowPeerTimeout / 8;

    [Fact]
    public async Task A_peer_that_reads_nothing_for_as_long_as_it_then_keeps_up_is_never_ended()
    {
        await using var nodes = await OpenAsync();
        using var left = LoadRoom.Leave(nodes.Master, 64 * 1024);

        // The stalls together last longer than SlowPeerTimeout.
        for (var burst = 0; burst < 5; burst++)
        {
            await StallAsync(nodes, burst, 2 * Eighth);
            await CatchUpAsync(nodes, burst);
            nodes.Advance(2 * Eighth);
        }

        Assert.Equal(1, ConnectionProbe.Count(nodes.Master));
        Assert.False(ConnectionProbe.AnyEnded(nodes.Master));
        await nodes.ReplyBodyAsync((5 * (ulong)PerBurst) + 1);
    }

    // Three eighths of a stall and one eighth without: the count is at most 5, 7 and 9 eighths at the end of the second,
    // the third and the fourth stall.
    [Fact]
    public async Task A_peer_that_reads_nothing_for_three_times_as_long_as_it_keeps_up_is_ended_in_its_fourth_stall_and_not_before()
    {
        await using var nodes = await OpenAsync();
        using var left = LoadRoom.Leave(nodes.Master, 64 * 1024);

        for (var burst = 0; burst < 3; burst++)
        {
            await StallAsync(nodes, burst, 3 * Eighth);
            Assert.False(ConnectionProbe.AnyEnded(nodes.Master), $"The peer was ended in its stall {burst + 1}.");
            await CatchUpAsync(nodes, burst);
            nodes.Advance(Eighth);
        }

        var flood = nodes.FloodAsync((3 * (ulong)PerBurst) + 1, PerBurst);
        await nodes.SendWaitsAsync();
        nodes.Advance((2 * Eighth) - TimeSpan.FromTicks(1));
        Assert.False(ConnectionProbe.AnyEnded(nodes.Master), "The peer was ended before the count reached SlowPeerTimeout.");
        nodes.Advance(TimeSpan.FromTicks(1));
        await Eventually.HoldsAsync(() => ConnectionProbe.Count(nodes.Master) == 0, "The peer was not ended once the count reached SlowPeerTimeout.");
        nodes.Peer.Dispose();
        await flood.WaitAsync(TestWait.Bound);
    }

    private Task _flood = Task.CompletedTask;

    private async Task StallAsync(ReplyNodes nodes, int burst, TimeSpan stall)
    {
        _flood = nodes.FloodAsync(((ulong)burst * (ulong)PerBurst) + 1, PerBurst);
        await nodes.SendWaitsAsync();
        nodes.Advance(stall);
    }

    // Reads every reply of the burst; the master then owes nothing and its reading goes on.
    private async Task CatchUpAsync(ReplyNodes nodes, int burst)
    {
        await nodes.Peer.Peer.ReceiveUntilAsync(frame => EndsTheReply(frame, (ulong)((burst + 1) * PerBurst)));
        await _flood;
        await Eventually.HoldsAsync(() => !ConnectionProbe.AnyPauseGrows(nodes.Master), "A send of the master still waited for a peer that has read everything.");
    }
}
