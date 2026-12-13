using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Primary;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Text;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;
using Moltaro.Lattice.Storage.Roots;
using static Moltaro.Lattice.Engine.Tests.Engine.Diagnostics.StatusChecks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Faults;

// A deliberate missing reservation belongs only in an isolated ring. The engine
// scenarios inject the same failure when an actual replacement hands off its old owner.
public sealed class RetirementBreachTests
{
    [Fact(Skip = Pending)]
    public void An_extra_table_cannot_overwrite_the_head_of_a_full_wrapped_retirement_queue()
    {
        var budget = new MemoryBudget(InstanceBudget.Segment);
        using var arena = new Arena(new ArenaOptions { MemoryLimit = InstanceBudget.Segment }, budget);
        var epochs = new ReadEpochs(ReadyLifecycle.Of(new object()));
        var retired = new RetiredMemory(epochs, arena, new RootTable(budget, pageLimit: null));
        retired.Reserve(4);
        for (var index = 1; index <= 4; index++)
        {
            retired.RetireTable(new object(), index);
        }

        Assert.Equal(2, retired.DrainStep(2));
        retired.Reserve(2);
        retired.RetireTable(new object(), 5);
        retired.RetireTable(new object(), 6);
        Assert.Equal(4, retired.Items.Capacity);
        var live = RetiredQueueItems.ItemsOf(retired.Items);
        Assert.Equal(new long[] { 3, 4, 5, 6 }, live.Select(item => item.Bytes));
        Assert.Throws<RetirementInvariantException>(() => retired.RetireTable(new object(), 7));
        Assert.Equal(live, RetiredQueueItems.ItemsOf(retired.Items));
        Assert.Equal(0, retired.ReservedPlaces);
    }

    [Fact(Skip = Pending)]
    public void An_extra_directory_cannot_overwrite_the_oldest_array_or_change_the_tags_of_a_full_wrapped_store()
    {
        var budget = new MemoryBudget(4096);
        budget.ReserveAfterReads(4);
        for (var length = 1; length <= 6; length++)
        {
            if (length == 5)
            {
                Assert.Equal(2, budget.ReleaseAfterReadsUpTo(2, 4));
                budget.ReserveAfterReads(2);
            }

            budget.ReleaseAfterReads(budget.Allocate<long>(length));
            budget.TagAfterReads(length);
        }

        var extra = budget.Allocate<long>(7);
        Assert.Throws<RetirementInvariantException>(() => budget.ReleaseAfterReads(extra));
        Assert.Equal((4, 4), budget.AfterReadsRoom);
        budget.Release(extra);
        for (var epoch = 3; epoch <= 6; epoch++)
        {
            var held = new List<HeldArray>();
            budget.ReportAfterReads(held, nameof(MemoryBudget));
            Assert.Equal(Enumerable.Range(epoch, 7 - epoch),
                held.Where(array => array.ElementType == typeof(long)).Select(array => array.Length));
            Assert.Equal(0, budget.ReleaseAfterReadsUpTo(epoch - 1, 4));
            Assert.Equal(1, budget.ReleaseAfterReadsUpTo(epoch, 4));
        }

        Assert.Equal(0L, budget.Charged);
    }

    [Theory(Skip = Pending)]
    [InlineData("primary table")]
    [InlineData("overflow directory")]
    [InlineData("text leaf")]
    [InlineData("published root")]
    public async Task A_broken_handoff_faults_the_master_and_preserves_the_original_cause_and_dispatch_boundary(string owner)
    {
        var cause = new RetirementInvariantException();
        var allocator = new CountingNativeAllocator();
        var inputs = new EngineTestInputs
        {
            Allocator = allocator,
            IndexSeed = 0,
            DisableBackgroundMaintenance = true,
            BeforeRetirement = kind =>
            {
                if (owner == "primary table" && kind == RetiredKindEnum.IndexTable
                    || owner == "published root" && kind == RetiredKindEnum.Root)
                {
                    throw cause;
                }
            },
            BeforeArrayRetirement = element =>
            {
                if (owner == "overflow directory" && element == typeof(OverflowPage)
                    || owner == "text leaf" && element == typeof(long))
                {
                    throw cause;
                }
            },
        };
        var schema = owner == "text leaf" ? TextSchema.Utf8 : PieceSchema.Schema;
        await using var master = await EngineMaster.OpenAsync(schema, inputs);
        Task write;
        if (owner == "text leaf")
        {
            var depots = master.Set<TextSchema.Depot>();
            await depots.InsertAsync(new TextSchema.Depot { Id = 1, Area = "first" });
            write = depots.InsertAsync(new TextSchema.Depot { Id = 2, Area = "second" }).AsTask();
        }
        else
        {
            var pieces = master.Set<PieceSchema.Piece>();
            if (owner == "published root")
            {
                await pieces.InsertAsync(PieceSchema.Of(1, 8));
                write = pieces.UpsertAsync(PieceSchema.Of(1, 16)).AsTask();
            }
            else
            {
                // Nine distinct keys outgrow the first primary table. Fifteen
                // colliding keys outgrow the directory of overflow pages.
                var keys = owner == "primary table" ? Enumerable.Range(1, 9).Select(id => (long)id).ToArray() : CollidingKeys.Of(15);
                foreach (var key in keys[..^1])
                {
                    await pieces.InsertAsync(PieceSchema.Of(key, 8));
                }

                write = pieces.InsertAsync(PieceSchema.Of(keys[^1], 8)).AsTask();
            }
        }

        var fault = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
        Assert.Equal(owner == "published root" ? LatticeErrorEnum.IndeterminateOutcome : LatticeErrorEnum.Unavailable, fault.Error);
        Assert.Same(cause, fault.GetBaseException());
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Equal(LatticeStatusReasonEnum.Faulted, master.GetLocalStatus().Reason);
        Assert.Equal(LatticeMaintenanceFailureEnum.None, master.GetLocalStatus().MaintenanceFailure);
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => master.CreateWriteBatch()).Error);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        allocator.ExpectEverythingReturned();
    }

    [Theory(Skip = Pending)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_breach_in_preparation_or_publication_faults_the_receiving_child(bool preparation)
    {
        var allocator = new CountingNativeAllocator();
        var failed = false;
        var inputs = new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeRetirement = kind =>
            {
                if (kind == (preparation ? RetiredKindEnum.IndexTable : RetiredKindEnum.Root))
                {
                    failed = true;
                    throw new RetirementInvariantException();
                }
            },
        };
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, inputs);
        var source = master.Set<PieceSchema.Piece>();
        var local = child.Set<PieceSchema.Piece>();
        for (var id = 1; id <= (preparation ? 8 : 1); id++)
        {
            await source.InsertAsync(PieceSchema.Of(id, 8));
        }

        await child.WaitForPositionAsync(master.Position, Bound);
        await source.UpsertAsync(PieceSchema.Of(preparation ? 9 : 1, 16));
        await child.FollowingTask!.WaitAsync(Bound);
        Assert.True(failed);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, child.State);
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => local.Get(1L)).Error);
        await child.CloseAsync().AsTask().WaitAsync(Bound);
        allocator.ExpectEverythingReturned();
    }
}
