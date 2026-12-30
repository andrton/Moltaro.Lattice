using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// A checkpoint whose batch the budget refuses gives back all it took: the charge of the arrays made before the
// refused one, and the changes it took from the schedule, so that the next checkpoint is due without a new write
// (docs/design/checkpoint-and-load.md, "Checkpoint"). The batch makes three arrays of CheckpointBatchRoots elements
// in turn: the roots, where their rows start and where they end. The refusal is a test's own checkpoint, while the
// worker waits for the age of the changes on its clock.
public sealed class RefusedCheckpointTests
{
    private const int Roots = 8;

    private static readonly TimeSpan Age = TimeSpan.FromMinutes(1);

    private static readonly long[] BatchArrays =
        [MemoryBudget.ArrayBytes<LatticeSavedRoot>(Roots), MemoryBudget.ArrayBytes<long>(Roots), MemoryBudget.ArrayBytes<long>(Roots)];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_checkpoint_refused_at_each_array_of_its_batch_returns_the_charge_keeps_the_base_and_leaves_the_next_one_due(int refused)
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, maintenance: true);
        var pieces = master.Set<PieceSchema.Piece>();
        for (var id = 1; id <= 3; id++)
        {
            await pieces.InsertAsync(PieceSchema.Of(id, 4)).AsTask().WaitAsync(Bound);
        }

        await Eventually.HoldsAsync(() => time.ArmedTimers == 1, "The worker did not wait for the age of the changes.");
        var charged = master.Budget.Charged;

        using (LeaveAbout(master, RoomRefusing(refused), out _))
        {
            var held = master.Budget.Charged;
            var refusal = await Assert.ThrowsAsync<BudgetRefusedException>(() => master.CheckpointAsync().WaitAsync(Bound));
            Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
            Assert.Equal(held, master.Budget.Charged);
        }

        Assert.Equal(charged, master.Budget.Charged);
        Assert.Empty(provider.Moves);
        Assert.Equal(0UL, provider.Head.BaseSequence);

        time.Advance(Age);
        time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => provider.Moves.Count == 1, "The next checkpoint did not run without a new write.");
        Assert.Equal(master.Position.Sequence, provider.Head.BaseSequence);
        Assert.Equal(3, provider.Base.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_refused_checkpoint_then_another_write_and_a_retry_save_everything_and_a_reopen_restores_the_data(int refused)
    {
        var provider = new ControlledProvider();
        await using (var master = await OpenAsync(provider, new ControlledTime(), maintenance: false))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= 3; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, 4)).AsTask().WaitAsync(Bound);
            }

            using (LeaveAbout(master, RoomRefusing(refused), out _))
            {
                await Assert.ThrowsAsync<BudgetRefusedException>(() => master.CheckpointAsync().WaitAsync(Bound));
            }

            await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);
            await pieces.InsertAsync(PieceSchema.Of(4, 5)).AsTask().WaitAsync(Bound);
            var saved = await master.CheckpointAsync().WaitAsync(Bound);
            Assert.Equal(master.Position.Sequence, saved.Position);
            Assert.Equal(saved.Position, provider.Head.BaseSequence);
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(0, Assert.NotNull(reopened.Recovery).Entries);
        Assert.Equal([(2L, 4), (3L, 4), (4L, 5)],
            reopened.Set<PieceSchema.Piece>().Enumerate().OrderBy(piece => piece.Id).Select(piece => (piece.Id, piece.Name.Length)));
    }

    // The room that holds the arrays of the batch before the one given and is 16 bytes short of it.
    private static long RoomRefusing(int refused) => BatchArrays.Take(refused).Sum() - 16;

    // A master of four segments whose checkpoints save batches of Roots roots; with maintenance, its worker runs a
    // checkpoint once the oldest change is Age old on the clock given, and only then.
    private static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, ControlledTime time, bool maintenance)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            MemoryLimit = 4L * Segment,
            CheckpointAge = Age,
        }, new EngineTestInputs
        {
            CheckpointTime = time,
            CheckpointBatchRoots = Roots,
            DisableBackgroundMaintenance = !maintenance,
        });

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }
}
