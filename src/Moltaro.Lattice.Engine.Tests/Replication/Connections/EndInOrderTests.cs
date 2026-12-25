using Moltaro.Lattice.Engine.Tests.Engine;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// A child that closes ends its connection in order, which tells its master to keep nothing for it
// (docs/design/milestone-1-engine-contract.md, "A connection on the master"). Its master may have sent bytes it never read.
public sealed class EndInOrderTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100_000)]
    public async Task A_peer_that_waits_for_the_connection_reads_its_end_and_no_reset_though_its_own_bytes_were_never_read(int unread)
    {
        using var peer = await ConnectedPeer.ConnectAsync();
        await peer.SendAsync(new byte[unread]);
        await Eventually.HoldsAsync(() => peer.Socket.Available >= Math.Min(unread, 1), "What the peer sent did not arrive.");
        var reading = peer.ReceiveAsync();

        peer.Connection.Dispose();

        Assert.Equal(0, await reading.WaitAsync(Bound));
    }
}
