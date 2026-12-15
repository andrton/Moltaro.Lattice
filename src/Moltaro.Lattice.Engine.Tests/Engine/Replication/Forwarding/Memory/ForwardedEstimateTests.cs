using Moltaro.Lattice.Access;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A write a child forwards reserves its estimate on the master as a write made on the master does, and a
// refusal goes through the same resolution (docs/decisions/write-admission.md, "Master writes under memory
// pressure"): it is refused only when it does not fit beside the stored data, never for memory that is
// retired and not freed yet. The memory of the master is held once a forwarded request has arrived, or before
// a write on the master is made. Retired memory here is the tables the primary index of Piece replaced as it
// grew: the publishing thread leaves them retired until a drain, since neither threshold of a look is reached.
public sealed class ForwardedEstimateTests
{
    // Enough keys that the primary index grows five times and the next insert does not grow it again.
    private static readonly long[] Grown = [.. Enumerable.Range(1, 200).Select(key => (long)key)];

    private const long Inserted = 1_000;

    public static IEnumerable<TheoryDataRow<string, bool>> Writes =>
        from kind in new[] { "insert", "replace", "update", "batch" }
        from forwarded in new[] { false, true }
        select new TheoryDataRow<string, bool>(kind, forwarded);

    // A batch on the master reserves its estimate as its member is added (BatchInputCharge), so it is built
    // before the memory is held; every other write reserves its estimate when it is prepared.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_write_whose_estimate_fits_only_once_retired_memory_is_freed_commits_on_the_master_and_through_a_child(string kind, bool forwarded)
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        await nodes.StoreAsync(Grown);

        // The premise: what is retired would hold the estimate, and nothing else would.
        Assert.True(nodes.Master.Counters.RetiredIndexBytes >= UnitEstimate(1) + 1024,
            $"The tables retired hold {nodes.Master.Counters.RetiredIndexBytes} bytes, too few for the write and its margin.");

        var node = forwarded ? nodes.Child : nodes.Master;
        var commit = Prepare(node, kind, onMaster: !forwarded);
        LatticeWriteResult written;
        using (forwarded ? nodes.LeaveAtNextRequestFrame(0) : LeaveAbout(nodes.Master, 0, out _))
        {
            written = await commit().WaitAsync(Bound);
        }

        Assert.True(written.Changed);
        await nodes.Child.WaitForPositionAsync(written.Position, Bound);
        ExpectWritten(nodes.Master, kind);
        ExpectWritten(nodes.Child, kind);
        if (forwarded || kind != "batch")
        {
            Assert.Equal(0, nodes.Master.Counters.RetiredIndexBytes);
        }

        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

    // Nothing is retired: the write could fit only beside less of the stored data.
    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_write_that_does_not_fit_beside_the_stored_data_is_refused_with_Memory_on_the_master_and_through_a_child_that_keeps_its_master(string kind, bool forwarded)
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        await nodes.StoreAsync(1);
        nodes.Master.DrainRetired();
        var position = nodes.Master.Position;
        var node = forwarded ? nodes.Child : nodes.Master;

        using (forwarded ? nodes.LeaveAtNextRequestFrame(0) : LeaveAbout(nodes.Master, 0, out _))
        {
            await RefusedAsync(Task.Run(() => Prepare(node, kind, onMaster: !forwarded)()), LatticeLimitEnum.Memory);
        }

        Assert.Equal(position, nodes.Master.Position);
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(Inserted));
        Assert.Equal(8, nodes.Master.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);
        ExpectAtRest(nodes.Master, nodes.Allocator);
        await nodes.ExpectTheChildKeptItsMasterAsync(2);
    }

    // The write of the kind, made through the node: an insert and a batch add Inserted, a replace and an update
    // change entity 1. A batch is built now, when it is a batch of the master; the other writes are made later.
    private static Func<Task<LatticeWriteResult>> Prepare(EngineDatabase node, string kind, bool onMaster)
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
                if (onMaster)
                {
                    var built = node.CreateWriteBatch();
                    built.Insert(PieceSchema.Of(Inserted, 8));
                    return () => built.CommitAsync().AsTask();
                }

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
