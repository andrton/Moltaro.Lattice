using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

public sealed class DurableBoundaryTests
{
    [Fact]
    public async Task A_failed_clock_advance_cannot_report_expiry_for_a_write_that_can_execute_after_reopen()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var ids = new List<LatticeOperationId>();
        var closed = TimeSpan.FromMinutes(2);
        await using var master = await OpenAsync(provider, time, ids.Add);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set<PieceSchema.Piece>();
        var blocker = pieces.DeleteAsync(9L).AsTask();
        await held.ReachedAsync(blocker);
        var piece = PieceSchema.Of(1, 4);
        var write = pieces.InsertAsync(piece).AsTask();
        var id = ids[^1];
        provider.Committing = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "Clock advance rolled back.");
        time.Advance(closed);
        held.Release();

        await blocker.WaitAsync(Bound);
        var failure = await FailureAsync(write, LatticeErrorEnum.Unavailable, id);

        // The store rolled the advance back with certainty: the master goes on.
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Single(provider.Journal);
        Assert.False(provider.Receipts.ContainsKey(id));
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        provider.Committing = null;
        time.AdjustUtc(-closed);
        await using var reopened = await OpenAsync(provider, time);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await reopened.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
        var retry = await reopened.Set<PieceSchema.Piece>().InsertAsync(piece, id).AsTask().WaitAsync(Bound);
        Assert.Equal(id, retry.OperationId);
        Assert.Equal(2, provider.Journal.Count);
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
    }

    [Fact]
    public async Task A_conflicting_retry_waiting_for_lookup_cannot_hide_the_original_receipt_from_a_matching_retry()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var original = await master.Set("Piece").DeleteAsync(1L);
        var id = original.OperationId;
        await master.CloseAsync();

        await using var reopened = await OpenAsync(provider);
        using var held = new HeldEngineCallback();
        provider.LookingUp = _ => held.HoldAsync();
        var pieces = reopened.Set("Piece");
        var wrong = pieces.DeleteAsync(2L, id).AsTask();
        await held.ReachedAsync(wrong);
        var same = pieces.DeleteAsync(1L, id).AsTask();
        held.Release();

        await FailureAsync(wrong, LatticeErrorEnum.OperationConflict, id);
        Assert.Equal(original, await same.WaitAsync(Bound));
        Assert.Single(provider.Journal);
    }
}
