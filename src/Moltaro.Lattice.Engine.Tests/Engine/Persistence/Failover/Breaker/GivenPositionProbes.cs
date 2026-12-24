using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;
using Piece = Moltaro.Lattice.Engine.Tests.Engine.PieceSchema.Piece;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.Breaker;

// A probe against "a wait never fails with HistoryMismatch for a position whose write the node holds"
// (docs/decisions/session-consistency.md, "A position names its leadership"), for every place that gives a position out:
// each kind of write, one that changes nothing, a repeat, the status of an operation and of a node, and the exception of a
// write the child could not apply in time, on the master and through a child. Each is asked for in its own leadership, in
// the next one before and after it wrote, and in the third, on a master, on its child and on a child without a master.
public sealed class GivenPositionProbes
{
    private readonly List<(string From, string Position)> _given = [];

    [Fact]
    public async Task Every_position_given_out_is_taken_by_every_later_node_that_holds_its_write()
    {
        var store = new ControlledProvider();
        LatticeOperationId original;
        await using (var nodes = await Nodes.OpenAsync(store))
        {
            GiveStatus("a new store", nodes.Master, nodes.Child);
            await WriteEveryWayAsync("first, master", nodes.Master, 100);
            await WriteEveryWayAsync("first, child", nodes.Child, 200);
            original = await GiveFailureAsync("first, a child that closed", nodes.Master, 300);
            await ExpectAsync(nodes);
        }

        await using (var nodes = await Nodes.OpenAsync(store))
        {
            // The leadership has written nothing: whatever it gives out names the one before it.
            GiveStatus("second, before a write", nodes.Master, nodes.Child);
            foreach (var node in new[] { nodes.Master, nodes.Child })
            {
                Give("second, a delete of nothing", (await node.Set<Piece>().DeleteAsync(999L)).Position);
                Give("second, a repeat", (await node.Set<Piece>().InsertAsync(PieceSchema.Of(300, 8), original)).Position);
                Give("second, an earlier operation", (await node.GetOperationStatusAsync(original)).Result!.Value.Position);
                await using var locked = await node.Locks.AcquireExclusiveAsync("name");
            }

            await ExpectAsync(nodes);
            await WriteEveryWayAsync("second, child", nodes.Child, 400);
            await WriteEveryWayAsync("second, master", nodes.Master, 500);
            await ExpectAsync(nodes);
        }

        await using (var nodes = await Nodes.OpenAsync(store))
        {
            await ExpectAsync(nodes);
            await using var locked = await nodes.Child.Locks.AcquireSharedAsync("name");
            await nodes.Master.DisposeAsync();
            await Eventually.HoldsAsync(() => nodes.Child.GetLocalStatus().Connection == LatticeConnectionStateEnum.Disconnected,
                "The child did not notice that its master closed.");
            Expect(nodes.Child);
        }
    }

    private void Give(string from, LatticePosition position) => _given.Add((from, position.ToString()));

    private void GiveStatus(string from, params EngineDatabase[] nodes)
    {
        foreach (var node in nodes)
        {
            Give($"{from}, status", node.GetLocalStatus().Position!.Value);
            Give($"{from}, position", node.Position);
        }
    }

    private async Task WriteEveryWayAsync(string from, EngineDatabase node, long id)
    {
        var pieces = node.Set<Piece>();
        var inserted = await pieces.InsertAsync(PieceSchema.Of(id, 8));
        Give($"{from}, insert", inserted.Position);
        Give($"{from}, replace", (await pieces.ReplaceAsync(PieceSchema.Of(id, 9))).Position);
        Give($"{from}, upsert of an entity that exists", (await pieces.UpsertAsync(PieceSchema.Of(id, 10))).Position);
        Give($"{from}, upsert of a new one", (await pieces.UpsertAsync(PieceSchema.Of(id + 1, 8))).Position);
        var update = pieces.CreateUpdate(id);
        update.Assign("Count", -1);
        Give($"{from}, update", (await update.CommitAsync()).Position);
        Give($"{from}, delete", (await pieces.DeleteAsync(id + 1)).Position);
        Give($"{from}, delete of nothing", (await pieces.DeleteAsync(id + 1)).Position);
        using (var batch = node.CreateWriteBatch())
        {
            batch.Insert(PieceSchema.Of(id + 2, 8));
            batch.Delete<Piece, long>(id);
            Give($"{from}, batch", (await batch.CommitAsync()).Position);
        }

        Give($"{from}, repeat", (await pieces.InsertAsync(PieceSchema.Of(id, 8), inserted.OperationId)).Position);
        Give($"{from}, status of the operation", (await node.GetOperationStatusAsync(inserted.OperationId)).Result!.Value.Position);
        GiveStatus(from, node);
    }

    // The master committed the write and answered; the child holds back what it receives and closes before it applied it.
    private async Task<LatticeOperationId> GiveFailureAsync(string from, EngineDatabase master, long id)
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!),
            new EngineTestInputs { BeforeChildApplicationWait = () => answered.TrySetResult() });
        using var held = child.SuspendApplying();
        var writing = child.Set<Piece>().InsertAsync(PieceSchema.Of(id, 8)).AsTask();
        await answered.Task.WaitAsync(Bound);
        await child.CloseAsync().AsTask().WaitAsync(Bound);
        var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
        Give(from, failure.CommittedPosition!.Value);
        return failure.OperationId!.Value;
    }

    private async Task ExpectAsync(Nodes nodes)
    {
        await nodes.Child.WaitForPositionAsync(nodes.Master.Position);
        Expect(nodes.Master);
        Expect(nodes.Child);
    }

    private void Expect(EngineDatabase node) =>
        Assert.All(_given, given => ExpectApplied(node, LatticePosition.Parse(given.Position)));

    private sealed class Nodes(EngineDatabase master, EngineDatabase child) : IAsyncDisposable
    {
        public EngineDatabase Master { get; } = master;

        public EngineDatabase Child { get; } = child;

        public static async Task<Nodes> OpenAsync(ControlledProvider store)
        {
            var master = await OpenMasterAsync(store);
            return new Nodes(master, await OpenChildAsync(master));
        }

        public async ValueTask DisposeAsync()
        {
            await Child.DisposeAsync();
            await Master.DisposeAsync();
        }
    }
}
