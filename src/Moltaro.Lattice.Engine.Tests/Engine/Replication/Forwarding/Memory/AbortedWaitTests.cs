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
        var asksOfTheMaster = new SocketAsks();
        var asksOfTheChild = new SocketAsks();
        await using var nodes = await BreakerNodes.OpenAsync(asksOfTheMaster: asksOfTheMaster, asksOfTheChild: asksOfTheChild);
        var (master, child) = (nodes.Master, nodes.Child);
        var follower = child.Follower!;

        var start = master.Position.Sequence;
        var heldAtTheChild = asksOfTheChild.HoldNextAsync();
        ChildConnection connection;
        Task<LatticeWriteResult> writing;

        // The child already waits at its socket: after a heartbeat of the master it asks anew.
        await Eventually.HoldsAsync(() =>
        {
            nodes.PassAHeartbeat();

            return heldAtTheChild.IsCompleted;
        }, "The child did not ask anew after a heartbeat.");

        using (LoadRoom.Leave(master, 0))
        {
            (connection, var heldAtTheMaster, writing) = await WaitForMemoryAsync(nodes, asksOfTheMaster);

            // Memory comes only after these: it ends the receive of the master.
            await AbortAsync(asksOfTheMaster, heldAtTheMaster);
            await AbortAsync(asksOfTheChild, await heldAtTheChild);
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
        var asks = new SocketAsks();
        await using var nodes = await BreakerNodes.OpenAsync(asksOfTheMaster: asks);
        var master = nodes.Master;
        Task writing;

        using (LoadRoom.Leave(master, 0))
        {
            (var connection, var held, writing) = await WaitForMemoryAsync(nodes, asks);
            var heldOnceMore = asks.HoldNextAsync();
            held.Abort();
            await Eventually.HoldsAsync(() => heldOnceMore.IsCompleted || !IsKept(), "The receive was not asked for once more.");
            Assert.True(IsKept(), "The first abort ended the connection.");
            (await heldOnceMore).Abort();

            // The child comes back at once, on another connection.
            await Eventually.HoldsAsync(() => !IsKept(), "The master still held the connection after its receive had been aborted twice in a row.");

            bool IsKept() => ConnectionProbe.Connections(master).Contains(connection);
        }

        // The child has sent the request and does not learn what became of it.
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(await Eventually.EndsAsync(writing)).Error);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));
    }

    // A write of the child whose request waits on the master in the line of memory, its connection there and the receive by which
    // the master watches the child meanwhile: the first after the frame of the request.
    private static async Task<(ChildConnection Connection, HeldAsk Watch, Task<LatticeWriteResult> Writing)> WaitForMemoryAsync(BreakerNodes nodes, SocketAsks asks)
    {
        var connection = Assert.Single(ConnectionProbe.Connections(nodes.Master));
        var watch = asks.HoldNextAsync(() => ConnectionProbe.HasTakenARequest(connection));
        var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
        await Eventually.HoldsAsync(() => writing.IsCompleted || (watch.IsCompleted && nodes.PieceAttempts.Count == 1 && nodes.Master.Budget.HasWaiter),
            "The piece of the request did not come to wait in the line of memory.");
        Assert.False(writing.IsCompleted, "The write ended without a wait for memory.");

        return (connection, await watch, writing);
    }

    // Aborts the receive and waits until it has been asked for once more.
    private static async Task AbortAsync(SocketAsks asks, HeldAsk held)
    {
        var asked = asks.Count;
        held.Abort();
        await Eventually.HoldsAsync(() => asks.Count > asked, "The receive was not asked for once more.");
    }
}
