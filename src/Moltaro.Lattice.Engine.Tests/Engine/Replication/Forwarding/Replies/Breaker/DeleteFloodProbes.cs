using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Replies.Breaker;

// A single delete that the full budget refuses a piece is read in place and owes an uncharged reply
// (docs/design/milestone-1-engine-contract.md, "Memory" and "A pause of the reading"). When its result has no room, it
// waits for it, so its reply is not recorded and the reading does not pause: what a peer that floods such deletes and
// reads nothing makes the master hold has to have a bound all the same, as for status requests (StatusFloodTests).
public sealed class DeleteFloodProbes
{
    private const int Flood = 64 * 1024;

    // Generous: far more writes than a durable master admits at once.
    private const int Admitted = 1024;

    [Fact]
    public async Task A_peer_that_floods_deletes_at_a_full_budget_and_reads_nothing_holds_the_master_to_a_bounded_number_of_requests()
    {
        await using var nodes = await ReplyNodes.OpenAsync();
        var taken = nodes.Accepted;
        var managed = GC.GetTotalMemory(forceFullCollection: true);
        using var left = LoadRoom.Leave(nodes.Master, 0);
        var full = nodes.Master.Budget.Charged;

        var flood = PeerFlood.SendAsync(nodes.Peer, Flood, (id, sequence) => PeerFlood.Fresh(nodes.Peer,
            ForwardPayload.Request(ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf($"absent {id}"), []), id, sequence));
        await PeerFlood.SettledAsync(nodes, taken, Flood);

        var held = nodes.Held;
        var grown = GC.GetTotalMemory(forceFullCollection: true) - managed;
        var charged = nodes.Master.Budget.Charged - full;
        nodes.Peer.Dispose();
        await flood;
        Assert.True(held <= Admitted,
            $"The master held {held} deletes of a peer that reads nothing: {grown} bytes of managed memory, {charged} of them charged.");
    }
}
