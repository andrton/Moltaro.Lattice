using System.Net.Sockets;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication.Connections;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// While a request waits for memory the master watches the connection (docs/design/milestone-1-engine-contract.md, "A pause of
// the reading"). An abort of that receive which the master did not ask for says nothing about the child, but a second abort
// of the same receive, with no byte received between the two, ends the connection.
public sealed class AbortedWaitTests
{
    // The master watches the connection, and the child waits on it for the outcome of its write.
    [Fact]
    public async Task A_write_whose_request_waits_for_memory_commits_once_when_the_system_aborts_the_receive_at_both_ends_of_the_link()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

        var aborted = 0;
        using var aborts = new AtTheAbort(() => Interlocked.Increment(ref aborted));
        await using var nodes = await BreakerNodes.OpenAsync(onTheReaders: aborts.Follow);
        var (master, child) = (nodes.Master, nodes.Child);
        var follower = child.Follower!;
        var start = master.Position.Sequence;
        ChildConnection connection;
        Task<LatticeWriteResult> writing;

        using (LoadRoom.Leave(master, 0))
        {
            (connection, writing) = await WaitForMemoryAsync(nodes);
            var before = Volatile.Read(ref aborted);
            await SystemAbort.OnceAsync(SocketOf(connection));
            await SystemAbort.OnceAsync(ConnectionProbe.SocketOf(follower.Link.Connection));

            // Memory that comes before the receive of the master has thrown would end it as cancelled.
            await Eventually.HoldsAsync(() => Volatile.Read(ref aborted) >= before + 2, "The receives at the two ends did not end with the abort.");
        }

        Assert.Null(await Eventually.EndsAsync(writing));
        Assert.Equal(start + 1, (await writing).Position.Sequence);
        Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));

        // The next write goes over the same link.
        var next = await child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
        Assert.Equal(start + 2, next.Position.Sequence);
        Assert.Same(connection, Assert.Single(ConnectionProbe.Connections(master)));
        Assert.Same(follower, child.Follower);
    }

    [Fact]
    public async Task A_connection_whose_receive_the_system_aborts_twice_in_a_row_while_a_request_waits_for_memory_ends()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), SystemAbort.OnlyWindows);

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
    private static async Task<(ChildConnection Connection, Task<LatticeWriteResult> Writing)> WaitForMemoryAsync(BreakerNodes nodes)
    {
        var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await Eventually.HoldsAsync(() => writing.IsCompleted || (nodes.PieceAttempts.Count == 1 && nodes.Master.Budget.HasWaiter),
            "The piece of the request did not come to wait in the line of memory.");

        return (Assert.Single(ConnectionProbe.Connections(nodes.Master)), writing);
    }

    private static Socket SocketOf(ChildConnection connection) => ConnectionProbe.SocketOf(ConnectionProbe.Frames(connection));
}
