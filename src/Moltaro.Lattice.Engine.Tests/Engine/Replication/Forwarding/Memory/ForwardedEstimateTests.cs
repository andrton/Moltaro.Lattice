using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A write a child forwards reserves its estimate on the master as a write made on the master does, and a
// refusal goes through the same resolution (docs/decisions/write-admission.md, "Master writes under memory
// pressure"): refused only when it does not fit beside the stored data, never for memory retired and not freed
// yet. Retired memory here is the tables the primary index of Piece replaced as it grew, which the publishing
// thread leaves retired until a drain, since neither threshold of a look is reached. A durable master follows
// the same rule; an insert and an update are made on it.
public sealed class ForwardedEstimateTests
{
    // Enough keys that the primary index grows five times and the next insert does not grow it again.
    private static readonly long[] Grown = [.. Enumerable.Range(1, 200).Select(key => (long)key)];

    private const long Inserted = 1_000;

    public static IEnumerable<TheoryDataRow<string, bool, bool>> Writes =>
        (from kind in new[] { "insert", "replace", "update", "batch" }
         from forwarded in new[] { false, true }
         select new TheoryDataRow<string, bool, bool>(kind, forwarded, false))
        .Concat(
            from kind in new[] { "insert", "update" }
            from forwarded in new[] { false, true }
            select new TheoryDataRow<string, bool, bool>(kind, forwarded, true));

    // The memory of the master is held once a forwarded request has arrived, or before a write on the master
    // is made; a batch on the master is built after it, so that its builder reserves the estimate of its member
    // when only retired memory would hold it.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_write_whose_estimate_fits_only_once_retired_memory_is_freed_commits_on_the_master_and_through_a_child(string kind, bool forwarded, bool durable)
    {
        await using var nodes = await ForwardingNodes.OpenAsync(store: durable ? new ControlledProvider() : null);
        await nodes.StoreAsync(Grown);

        // The premise: what is retired would hold the estimate, and nothing else would.
        Assert.True(nodes.Master.Counters.RetiredIndexBytes >= UnitEstimate(1) + 1024,
            $"The tables retired hold {nodes.Master.Counters.RetiredIndexBytes} bytes, too few for the write and its margin.");

        var node = forwarded ? nodes.Child : nodes.Master;
        var commit = Prepare(node, kind);
        LatticeWriteResult written;
        using (forwarded ? nodes.LeaveAtNextRequestFrame(0) : LeaveAbout(nodes.Master, 0, out _))
        {
            written = await commit().WaitAsync(Bound);
        }

        Assert.True(written.Changed);
        await nodes.Child.WaitForPositionAsync(written.Position, Bound);
        ExpectWritten(nodes.Master, kind);
        ExpectWritten(nodes.Child, kind);
        Assert.Equal(0, nodes.Master.Counters.RetiredIndexBytes);

        await Settled.WaitAsync(nodes.Master, nodes.Child);
        nodes.ExpectAtRest();
    }

    // Nothing is retired: the write could fit only beside less of the stored data. The refused write keeps
    // nothing of what it charged.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_write_that_does_not_fit_beside_the_stored_data_is_refused_with_Memory_on_the_master_and_through_a_child_that_keeps_its_master(string kind, bool forwarded, bool durable)
    {
        await using var nodes = await ForwardingNodes.OpenAsync(store: durable ? new ControlledProvider() : null);
        await nodes.StoreAsync(1);
        nodes.Master.DrainRetired();
        var position = nodes.Master.Position;
        var charged = nodes.Master.Budget.Charged;
        var node = forwarded ? nodes.Child : nodes.Master;

        using (forwarded ? nodes.LeaveAtNextRequestFrame(0) : LeaveAbout(nodes.Master, 0, out _))
        {
            await RefusedAsync(Task.Run(() => Prepare(node, kind)()), LatticeLimitEnum.Memory);
        }

        Assert.Equal(position, nodes.Master.Position);
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(Inserted));
        Assert.Equal(8, nodes.Master.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        Assert.Equal(charged, nodes.Master.Budget.Charged);
        nodes.ExpectAtRest();
        await nodes.ExpectTheChildKeptItsMasterAsync(2);
    }

    // The write of the kind, made through the node when the returned function runs: an insert and a batch add
    // Inserted, a replace and an update change entity 1.
    private static Func<Task<LatticeWriteResult>> Prepare(EngineDatabase node, string kind)
    {
        var pieces = node.Set<PieceSchema.Piece>();

        switch (kind)
        {
            case "insert":
                return () => pieces.InsertAsync(PieceSchema.Of(Inserted, 8)).AsTask();
            case "replace":
                return () => pieces.ReplaceAsync(PieceSchema.Of(1, 9)).AsTask();
            case "update":
                return () =>
                {
                    var update = pieces.CreateUpdate(1L);
                    update.Assign("Name", "updated");
                    return update.CommitAsync().AsTask();
                };
            default:
                return () =>
                {
                    var batch = node.CreateWriteBatch();
                    batch.Insert(PieceSchema.Of(Inserted, 8));
                    return batch.CommitAsync().AsTask();
                };
        }
    }

    private static void ExpectWritten(EngineDatabase node, string kind)
    {
        var pieces = node.Set<PieceSchema.Piece>();

        switch (kind)
        {
            case "replace":
                Assert.Equal(9, pieces.Get(1L)?.Name.Length);
                break;
            case "update":
                Assert.Equal("updated", pieces.Get(1L)?.Name);
                break;
            default:
                Assert.Equal(Inserted, pieces.Get(Inserted)?.Id);
                break;
        }
    }
}
