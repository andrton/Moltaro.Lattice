using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Closing;

// The close of a master whose accept has just taken a connection (docs/design/milestone-1-engine-contract.md, "The
// listener of a master"). Closed under that accept, a listening socket of Windows can leave the connection open with
// nobody to serve it, and the child waits for an answer until its OpenTimeout.
public sealed class CloseWhileAcceptingTests
{
    // The accept of the second connection is held before the master sees the connection. The child shows that the close has
    // come as far as the connections it serves.
    [Fact]
    public async Task A_closing_master_closes_its_listening_socket_only_after_its_accept_has_ended_and_ends_the_connection_that_accept_took()
    {
        using var port = new ClosedPort();
        using var accepting = new HeldEngineCallback();
        var accepted = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, port.Address, new EngineTestInputs
        {
            Listener = port.Socket,
            DescriptorNumber = _ =>
            {
                if (Interlocked.Increment(ref accepted) == 2)
                {
                    accepting.Hold();
                }

                return 0;
            },
        });
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        using var late = await Peer.ConnectAsync(master.ListenUri!);
        await accepting.ReachedAsync();

        var closing = master.CloseAsync().AsTask();
        await AwayAsync(child, LatticeStatusReasonEnum.MasterClosed);
        var closedUnderTheAccept = port.Socket.SafeHandle.IsClosed;
        accepting.Release();

        Assert.False(closedUnderTheAccept, "The listening socket was closed under an accept.");
        await closing.WaitAsync(Bound);
        Assert.True(port.Socket.SafeHandle.IsClosed);
        Assert.Empty(await late.ReceiveUntilTheEndAsync());
    }
}
