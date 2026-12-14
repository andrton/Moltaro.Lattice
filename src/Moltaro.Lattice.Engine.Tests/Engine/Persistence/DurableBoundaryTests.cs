using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableBoundaryTests
{
    [Fact]
    public async Task A_failed_clock_advance_cannot_report_expiry_for_an_admission_that_can_resume_after_reopen()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var retention = TimeSpan.FromTicks(1);
        await using var master = await OpenAsync(provider, time, retention: retention);
        provider.Admitted = () =>
        {
            time.Advance(retention);
            provider.Admitting = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "Clock advance rolled back.");
        };

        var piece = PieceSchema.Of(1, 4);
        var failure = await Assert.ThrowsAsync<LatticeException>(() =>
            master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound));
        var id = Assert.IsType<LatticeOperationId>(failure.OperationId);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Empty(provider.Journal);
        await master.CloseAsync();

        provider.Admitted = null;
        provider.Admitting = null;
        time.AdjustUtc(-retention);
        await using var reopened = await OpenAsync(provider, time, retention: retention);
        Assert.Equal(LatticeOperationStateEnum.Pending, (await reopened.GetOperationStatusAsync(id)).State);
        var retry = await reopened.Set<PieceSchema.Piece>().InsertAsync(piece, LatticeSession.ForRetry(id));
        Assert.Equal(id, retry.OperationId);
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
        var wrong = pieces.DeleteAsync(2L, LatticeSession.ForRetry(id)).AsTask();
        await held.ReachedAsync(wrong);
        var same = pieces.DeleteAsync(1L, LatticeSession.ForRetry(id)).AsTask();
        held.Release();

        await FailureAsync(wrong, LatticeErrorEnum.OperationConflict, id);
        Assert.Equal(original, await same.WaitAsync(Bound));
        Assert.Single(provider.Journal);
    }
}
