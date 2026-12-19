using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Replay;

// A retry of a write that committed is answered from its stored outcome, also when the budget of a durable master
// has no room left: a write known to have committed is never refused for memory, and the answer charges nothing.
// Each test commits a write, then holds a charged array that leaves less than eight bytes free (LeaveAbout).
public sealed class ReplayAtFullMemoryTests
{
    private const long Limit = 4L * InstanceBudget.Segment;

    [Fact]
    public async Task A_retry_of_a_committed_update_at_a_full_durable_master_replays_its_success_and_so_does_a_retry_that_joins_it()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, limit: Limit);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        var original = await Rename(pieces, out _).CommitAsync();
        master.DrainRetired();
        using var lookup = new HeldEngineCallback();
        provider.LookingUp = _ => lookup.HoldAsync();
        using var holder = LeaveAbout(master, 0, out _);
        var charged = master.InspectHeld().Charged;

        var retrying = Rename(pieces, out var retried).CommitAsync(original.OperationId).AsTask();
        await lookup.ReachedAsync(retrying);
        var joining = Rename(pieces, out var joined).CommitAsync(original.OperationId).AsTask();
        lookup.Release();

        Assert.Equal(original, await retrying.WaitAsync(Bound));
        Assert.Equal(original, await joining.WaitAsync(Bound));
        Assert.True(retried.Changed);
        Assert.True(joined.Changed);

        // The joining retry read the answer of the first one: the master looked the operation up once.
        Assert.Equal(original.OperationId, Assert.Single(provider.Lookups));
        Assert.Single(provider.Journal, entry => entry.OperationId == original.OperationId);
        Assert.Equal(charged, master.InspectHeld().Charged);
    }

    [Fact]
    public async Task A_retry_of_a_committed_write_batch_with_an_update_at_a_full_durable_master_replays_its_success()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, limit: Limit);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        using var first = Batch(master, out _);
        var original = await first.CommitAsync();

        // The builder charges its members as they are added, so the retry is built before the budget is full.
        master.DrainRetired();
        var before = master.InspectHeld().Charged;
        using var retry = Batch(master, out var renamed);
        var built = master.InspectHeld().Charged - before;
        using var holder = LeaveAbout(master, 0, out _);
        var charged = master.InspectHeld().Charged;

        var replayed = await retry.CommitAsync(original.OperationId).AsTask().WaitAsync(Bound);

        Assert.Equal(original, replayed);
        Assert.True(renamed.Changed);
        Assert.Single(provider.Journal, entry => entry.OperationId == original.OperationId);

        // The builder returns what it charged once the commit has ended; the replay charged and released nothing.
        Assert.Equal(charged - built, master.InspectHeld().Charged);
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("replace")]
    [InlineData("delete")]
    public async Task A_retry_of_a_committed_insert_replace_or_delete_at_a_full_durable_master_replays_its_success(string kind)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, limit: Limit);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        var original = await WriteAsync(pieces, kind);
        master.DrainRetired();
        using var holder = LeaveAbout(master, 0, out _);
        var charged = master.InspectHeld().Charged;

        var replayed = await RepeatAsync(pieces, kind, original.OperationId).WaitAsync(Bound);

        Assert.Equal(original, replayed);
        Assert.Single(provider.Journal, entry => entry.OperationId == original.OperationId);
        Assert.Equal(charged, master.InspectHeld().Charged);
    }

    private static LatticeUpdate Rename(ILatticeSet<PieceSchema.Piece> pieces, out LatticeCommandResult renamed)
    {
        var update = pieces.CreateUpdate(1L);
        renamed = update.Assign("Name", "renamed");
        return update;
    }

    private static ILatticeWriteBatch Batch(EngineDatabase master, out LatticeCommandResult renamed)
    {
        var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(2, 4));
        batch.Update(Rename(master.Set<PieceSchema.Piece>(), out renamed));
        return batch;
    }

    private static Task<LatticeWriteResult> WriteAsync(ILatticeSet<PieceSchema.Piece> pieces, string kind) => kind switch
    {
        "insert" => pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask(),
        "replace" => pieces.ReplaceAsync(PieceSchema.Of(1, 6)).AsTask(),
        _ => pieces.DeleteAsync(1L).AsTask(),
    };

    private static Task<LatticeWriteResult> RepeatAsync(ILatticeSet<PieceSchema.Piece> pieces, string kind, LatticeOperationId repeatOf) => kind switch
    {
        "insert" => pieces.InsertAsync(PieceSchema.Of(2, 4), repeatOf).AsTask(),
        "replace" => pieces.ReplaceAsync(PieceSchema.Of(1, 6), repeatOf).AsTask(),
        _ => pieces.DeleteAsync(1L, repeatOf).AsTask(),
    };
}
