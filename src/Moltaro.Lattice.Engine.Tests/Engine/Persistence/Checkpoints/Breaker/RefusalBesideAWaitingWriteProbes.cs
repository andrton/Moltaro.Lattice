using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Breaker;

// A checkpoint refused for memory while a write refused for memory waits for a held read: the checkpoint gives back
// all it charged, and the write either completes once the read has left or is WriteRejected with Limit Memory, as
// docs/design/write-path.md, "The refusal", says; it is never left waiting. The read holds the first state of a piece
// of 3 MiB, which a replace retired, and the test holds the budget but for less than the first array of a batch.
public sealed class RefusalBesideAWaitingWriteProbes
{
    private const int Large = 3 * 1024 * 1024;

    private const int Roots = 8;

    private static readonly int Segment = new ArenaOptions().SegmentSize;

    // The budget the test holds is given back before the read leaves, or only after the write has ended.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_checkpoint_refused_while_a_write_waits_for_memory_gives_back_its_charge_and_the_write_ends_as_documented(bool releasedFirst)
    {
        var provider = new ControlledProvider();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
        }, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = 3L * Segment + 1024 * 1024 },
            Allocator = new NativeAllocator(),
            CheckpointBatchRoots = Roots,
            DisableBackgroundMaintenance = true,
        });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, name: 10, data: Large));
        using var read = await HeldRead.StartAsync(master, () => pieces.Get(1L)?.Name.Length);
        await Task.Run(() => pieces.ReplaceAsync(PieceSchema.Of(1, name: 11, data: Large)).AsTask()).WaitAsync(Bound);

        var hold = LeaveAbout(master, MemoryBudget.ArrayBytes<LatticeSavedRoot>(Roots) - 16, out _);
        Task<LatticeWriteResult>? waiting = null;
        try
        {
            var waits = RefusedWriteWait.Begins(master);
            waiting = Task.Run(() => pieces.ReplaceAsync(PieceSchema.Of(1, name: 12, data: Large)).AsTask());
            await RefusedWriteWait.ExpectWaitingAsync(waits, waiting);

            var charged = master.Budget.Charged;
            var refusal = await Assert.ThrowsAsync<BudgetRefusedException>(() => master.CheckpointAsync());
            Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
            Assert.Equal(charged, master.Budget.Charged);
            Assert.False(waiting.IsCompleted);

            if (releasedFirst)
            {
                hold.Dispose();
            }

            await read.ReleaseAsync();
            var ended = await Record.ExceptionAsync(() => waiting.WaitAsync(Bound));

            if (ended is null)
            {
                Assert.Equal(12, pieces.Get(1L)?.Name.Length);
            }
            else
            {
                Assert.False(releasedFirst, $"The write failed although the budget was given back before the read left: {ended}");
                var rejected = Assert.IsType<LatticeException>(ended);
                Assert.Equal(LatticeErrorEnum.WriteRejected, rejected.Error);
                Assert.Equal(LatticeLimitEnum.Memory, rejected.Limit);
                Assert.Equal(11, pieces.Get(1L)?.Name.Length);
            }
        }
        finally
        {
            hold.Dispose();
            read.Dispose();
            if (waiting is not null)
            {
                await Record.ExceptionAsync(() => waiting.WaitAsync(Bound));
            }
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(0UL, provider.Head.BaseSequence);
    }
}
