using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.ReplyNodes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies;

// The bound of the pause ends a peer that does not read what the master sends, never one that reads it as it comes,
// however long the master takes to send: here each send of the master takes a quarter of SlowPeerTimeout on its
// clocks, as a send behind a long load does, while the peer reads every byte at once. The budget is full, so the
// master owes one reply at a time and the twelve replies take three times SlowPeerTimeout.
public sealed class FastReaderTests
{
    private const int Requests = 12;

    [Fact]
    public async Task A_peer_that_reads_every_reply_as_it_is_sent_is_not_ended_however_long_the_master_takes_to_send_the_replies_it_owes()
    {
        var slow = 0;
        ReplyNodes? opened = null;
        await using var nodes = await OpenAsync(beforeSend: () =>
        {
            if (Volatile.Read(ref slow) == 1)
            {
                opened!.Move(SlowPeerTimeout / 4);
            }
        });
        opened = nodes;
        using var left = LoadRoom.Leave(nodes.Master, 0);

        Volatile.Write(ref slow, 1);
        await nodes.SendStatusRequestsAsync(1, Requests);
        var frames = await nodes.Peer.Peer.ReceiveUntilAsync(frame =>
        {
            nodes.DeliverDueTimers();
            return EndsTheReply(frame, Requests);
        });

        Assert.Equal(Requests, frames.Count(frame => frame.Kind == ForwardPayload.WriteReply && frame.EndsABody));

        // The connection goes on: one more request is answered on it.
        await nodes.SendStatusRequestsAsync(Requests + 1, 1);
        await nodes.Peer.Peer.ReceiveUntilAsync(frame =>
        {
            nodes.DeliverDueTimers();
            return EndsTheReply(frame, Requests + 1);
        });
        Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Master.State);
    }
}
