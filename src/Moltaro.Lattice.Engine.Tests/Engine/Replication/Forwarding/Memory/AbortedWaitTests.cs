using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication.Connections;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// While a request waits for memory the master watches the connection (docs/design/milestone-1-engine-contract.md, "A pause of
// the reading"). A failure of that receive which the master did not ask for says that the connection is lost.
public sealed class AbortedWaitTests
{
    [Fact]
    public async Task A_connection_whose_receive_the_system_aborts_while_a_request_waits_for_memory_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows ends an operation of a socket by an abort.");

        await using var nodes = await BreakerNodes.OpenAsync();
        var master = nodes.Master;
        Task writing;

        using (LoadRoom.Leave(master, 0))
        {
            writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await Eventually.HoldsAsync(() => writing.IsCompleted || (nodes.PieceAttempts.Count == 1 && master.Budget.HasWaiter),
                "The piece of the request did not come to wait in the line of memory.");

            var connection = Assert.Single(ConnectionProbe.Connections(master));
            Assert.True(SystemAbort.Of(ConnectionProbe.SocketOf(ConnectionProbe.Frames(connection))), "The master did not watch the connection.");

            // The child comes back at once, on another connection.
            await Eventually.HoldsAsync(() => !ConnectionProbe.Connections(master).Contains(connection),
                "The master still held the connection after its receive had failed.");
        }

        // The child has sent the request and does not learn what became of it.
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(await Eventually.EndsAsync(writing)).Error);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
    }
}
