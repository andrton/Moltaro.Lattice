using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

public sealed class DurableClockTests
{
    [Fact]
    public async Task An_expiry_found_by_a_queued_retry_stays_expired_after_clock_reversal()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time, retention: 2 * Tick);
        var pieces = master.Set("Piece");
        var old = await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        time.Advance(Tick);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var blocker = pieces.DeleteAsync(3L).AsTask();
        await held.ReachedAsync(blocker);
        var expired = pieces.DeleteAsync(1L, old.OperationId).AsTask();

        time.Advance(Tick);
        provider.Committing = _ =>
        {
            provider.Committing = null;
            time.AdjustUtc(-Tick);
            return Task.CompletedTask;
        };
        held.Release();
        await blocker.WaitAsync(Bound);
        await FailureAsync(expired, LatticeErrorEnum.OperationExpired, old.OperationId);
        Assert.Equal(2, provider.Journal.Count);
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        await using var next = await OpenAsync(provider, time, retention: 2 * Tick);
        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(old.OperationId).AsTask().WaitAsync(Bound)).State);
    }

    [Fact]
    public async Task An_expired_receipt_does_not_restart_the_status_deadline_to_save_the_clock_floor()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var second = TimeSpan.FromSeconds(1);
        await using var master = await OpenAsync(provider, time, retention: second, attempt: 3 * second);
        var original = await master.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound);
        provider.LookingUp = _ =>
        {
            time.Advance(2 * second);
            return Task.CompletedTask;
        };

        using var held = new HeldEngineCallback();
        provider.Committing = token => held.HoldAsync().WaitAsync(token);
        var status = master.GetOperationStatusAsync(original.OperationId).AsTask();
        await held.ReachedAsync(status);
        time.Advance(second);
        time.DeliverDueTimers();

        Assert.Equal(LatticeOperationStateEnum.Unknown, (await status.WaitAsync(Bound)).State);
        Assert.False(held.HasContinued);
    }
}
