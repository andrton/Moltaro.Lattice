using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableClockTests
{
    [Fact]
    public async Task An_expired_id_in_a_duplicate_group_stays_expired_after_clock_reversal()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var ids = new List<LatticeOperationId>();
        var tick = TimeSpan.FromTicks(1);
        await using var master = await OpenAsync(provider, time, ids.Add, 2 * tick);
        var pieces = master.Set("Piece");
        var old = await pieces.DeleteAsync(1L);
        time.Advance(tick);
        var template = await pieces.DeleteAsync(2L);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var blocker = pieces.DeleteAsync(3L).AsTask();
        await held.ReachedAsync(blocker);
        var expired = pieces.DeleteAsync(1L, LatticeSession.ForRetry(old.OperationId)).AsTask();
        var collision = pieces.DeleteAsync(2L).AsTask();
        var id = ids[^1];
        var admission = provider.Receipts[template.OperationId].Admission with { OperationId = id };
        provider.Receipts.Add(id, new(admission, LatticeOperationStateEnum.Pending, null, default));

        time.Advance(tick);
        provider.Admitting = _ =>
        {
            provider.Admitting = null;
            time.AdjustUtc(-tick);
            return Task.CompletedTask;
        };
        held.Release();
        await blocker.WaitAsync(Bound);
        await FailureAsync(expired, LatticeErrorEnum.OperationExpired, old.OperationId);
        await collision.WaitAsync(Bound);
        await master.CloseAsync();

        await using var next = await OpenAsync(provider, time, retention: 2 * tick);
        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(old.OperationId)).State);
    }

    [Fact]
    public async Task An_expired_receipt_does_not_restart_the_status_deadline_to_save_the_clock_floor()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var second = TimeSpan.FromSeconds(1);
        await using var master = await OpenAsync(provider, time, retention: second, attempt: 3 * second);
        var original = await master.Set("Piece").DeleteAsync(1L);
        provider.LookingUp = _ =>
        {
            time.Advance(2 * second);
            return Task.CompletedTask;
        };

        using var held = new HeldEngineCallback();
        provider.Admitting = token => held.HoldAsync().WaitAsync(token);
        var status = master.GetOperationStatusAsync(original.OperationId).AsTask();
        await held.ReachedAsync(status);
        time.Advance(second);
        time.DeliverDueTimers();

        Assert.Equal(LatticeOperationStateEnum.Unknown, (await status.WaitAsync(Bound)).State);
        Assert.False(held.HasContinued);
    }
}
