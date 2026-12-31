using System.Net.Sockets;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication.Connections;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// While a request waits for memory the master watches the connection (docs/design/milestone-1-engine-contract.md, "A pause of
// the reading"). An abort of that receive which the master did not ask for says nothing about the child, but a second abort
// of the same receive, with no byte received between the two, ends the connection.
public sealed class AbortedWaitTests
{
    private const string OnlyWindows = "Only Windows ends an operation of a socket by an abort.";

    [Fact]
    public async Task A_connection_whose_receive_the_system_aborts_once_while_a_request_waits_for_memory_stays_with_its_request()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        await using var nodes = await BreakerNodes.OpenAsync();
        var master = nodes.Master;
        ChildConnection connection;
        Task writing;

        using (LoadRoom.Leave(master, 0))
        {
            (connection, writing) = await WaitForMemoryAsync(nodes);
            Assert.True(SystemAbort.Of(SocketOf(connection)), "The master did not watch the connection.");
        }

        Assert.Null(await Eventually.EndsAsync(writing));
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Same(connection, Assert.Single(ConnectionProbe.Connections(master)));
    }

    [Fact]
    public async Task A_connection_whose_receive_the_system_aborts_twice_in_a_row_while_a_request_waits_for_memory_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), OnlyWindows);

        await using var nodes = await BreakerNodes.OpenAsync();
        var master = nodes.Master;
        Task writing;

        using (LoadRoom.Leave(master, 0))
        {
            (var connection, writing) = await WaitForMemoryAsync(nodes);
            var socket = SocketOf(connection);
            var aborts = 0;

            // The child comes back at once, on another connection.
            await Eventually.HoldsAsync(() =>
            {
                aborts += SystemAbort.Of(socket) ? 1 : 0;

                return !ConnectionProbe.Connections(master).Contains(connection);
            }, "The master still held the connection after its receive had been aborted again and again.");
            Assert.True(aborts >= 2, "The first abort ended the connection.");
        }

        // The child has sent the request and does not learn what became of it.
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(await Eventually.EndsAsync(writing)).Error);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
    }

    // A write of the child whose request waits on the master in the line of memory, and its connection there.
    private static async Task<(ChildConnection Connection, Task Writing)> WaitForMemoryAsync(BreakerNodes nodes)
    {
        var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await Eventually.HoldsAsync(() => writing.IsCompleted || (nodes.PieceAttempts.Count == 1 && nodes.Master.Budget.HasWaiter),
            "The piece of the request did not come to wait in the line of memory.");

        return (Assert.Single(ConnectionProbe.Connections(nodes.Master)), writing);
    }

    private static Socket SocketOf(ChildConnection connection) => ConnectionProbe.SocketOf(ConnectionProbe.Frames(connection));
}
