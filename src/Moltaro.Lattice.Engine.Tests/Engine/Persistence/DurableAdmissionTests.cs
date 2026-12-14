using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableAdmissionTests
{
    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false, -1)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    public async Task Reopen_preserves_the_generation_deadline_and_the_original_window(bool typed, int ticks)
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, time);
        var original = await master.Set("Piece").DeleteAsync(1L);
        var first = original.OperationId;
        var unused = new LatticeOperationId(first.History, first.Generation, Guid.NewGuid());
        await master.CloseAsync();

        time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(ticks));
        await using var next = await OpenAsync(provider, time);
        Assert.Equal(original, await DeleteAsync(first));
        if (ticks < 0)
        {
            Assert.Equal(unused, (await DeleteAsync(unused)).OperationId);
        }
        else
        {
            await FailureAsync(DeleteAsync(unused).AsTask(), LatticeErrorEnum.OperationExpired, unused);
            Assert.False(provider.Receipts.ContainsKey(unused));
        }

        ValueTask<Access.LatticeWriteResult> DeleteAsync(LatticeOperationId id) => typed
            ? next.Set<PieceSchema.Piece>().DeleteAsync(1L, LatticeSession.ForRetry(id))
            : next.Set("Piece").DeleteAsync(1L, LatticeSession.ForRetry(id));
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task Generation_rotation_is_durable_before_the_id_is_issued()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var states = new List<byte[]>();
        await using var master = await OpenAsync(provider, time, _ => states.Add(provider.Head.AdmissionState.ToArray()));
        var pieces = master.Set("Piece");
        var first = await pieces.DeleteAsync(1L);
        Assert.NotEmpty(states[0]);
        var confirmed = provider.Head.AdmissionState.ToArray();
        time.Advance(TimeSpan.FromMinutes(1));
        var second = await pieces.DeleteAsync(2L);
        Assert.Equal(first.OperationId.Generation + 1, second.OperationId.Generation);
        Assert.NotEqual(confirmed, states[1]);
        await master.CloseAsync();

        await using var reopened = await OpenAsync(provider, time);
        Assert.Equal(second.OperationId.Generation, (await reopened.Set("Piece").DeleteAsync(3L)).OperationId.Generation);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task A_new_window_closes_old_generations_without_shortening_existing_receipts()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, time);
        var first = await master.Set("Piece").DeleteAsync(1L);
        time.Advance(TimeSpan.FromMinutes(1));
        var second = await master.Set("Piece").DeleteAsync(1L);
        await master.CloseAsync();

        await using var next = await OpenAsync(provider, time, retention: TimeSpan.FromTicks(1));
        var items = next.Set("Piece");
        var fresh = await items.DeleteAsync(1L);
        var admission = provider.Receipts[fresh.OperationId].Admission;
        Assert.True(fresh.OperationId.Generation > second.OperationId.Generation);
        Assert.Equal(time.GetUtcNow(), admission.AdmittedAt);
        Assert.Equal(time.GetUtcNow().AddTicks(1), admission.ExpiresAt);
        time.Advance(TimeSpan.FromTicks(1));
        foreach (var original in new[] { first, second })
        {
            var id = original.OperationId;
            var unused = new LatticeOperationId(id.History, id.Generation, Guid.NewGuid());
            await FailureAsync(items.DeleteAsync(1L, LatticeSession.ForRetry(unused)).AsTask(),
                LatticeErrorEnum.OperationExpired, unused);
            Assert.Equal(original, await items.DeleteAsync(1L, LatticeSession.ForRetry(id)));
        }

        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(fresh.OperationId)).State);
        await next.CloseAsync();

        time.AdjustUtc(TimeSpan.FromMinutes(-2));
        await using var restarted = await OpenAsync(provider, time);
        Assert.Equal(LatticeOperationStateEnum.Expired, (await restarted.GetOperationStatusAsync(fresh.OperationId)).State);
        await FailureAsync(restarted.Set("Piece").DeleteAsync(1L, LatticeSession.ForRetry(fresh.OperationId)).AsTask(),
            LatticeErrorEnum.OperationExpired, fresh.OperationId);
        Assert.Equal(first, (await restarted.GetOperationStatusAsync(first.OperationId)).Result);
        Assert.Equal(3, provider.Journal.Count);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task An_expiry_observed_by_status_alone_survives_a_clock_reversal_and_restart()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, time, retention: TimeSpan.FromTicks(1));
        var result = await master.Set("Piece").DeleteAsync(1L);
        Assert.Equal(result, (await master.GetOperationStatusAsync(result.OperationId)).Result);
        var previous = provider.Head.AdmissionState.ToArray();
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(result.OperationId)).State);
        Assert.NotEqual(previous, provider.Head.AdmissionState.ToArray());
        Assert.Empty(provider.Admissions.Last());
        await master.CloseAsync();

        time.AdjustUtc(TimeSpan.FromMinutes(-1));
        await using var next = await OpenAsync(provider, time, retention: TimeSpan.FromTicks(1));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(result.OperationId)).State);
        await FailureAsync(next.Set("Piece").DeleteAsync(1L, LatticeSession.ForRetry(result.OperationId)).AsTask(),
            LatticeErrorEnum.OperationExpired, result.OperationId);
        Assert.Single(provider.Commits);
    }

    [Fact(Skip = PersistenceSkip.DurableCommit)]
    public async Task An_id_that_ages_out_while_waiting_for_storage_never_enters_a_new_admission()
    {
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        await using var master = await OpenAsync(provider, time);
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set("Piece");
        var first = pieces.DeleteAsync(1L).AsTask();
        await held.ReachedAsync(first);
        var id = new LatticeOperationId(master.Position.History, master.Parts!.Coordinator.Generation, Guid.NewGuid());
        var later = pieces.DeleteAsync(2L, LatticeSession.ForRetry(id)).AsTask();
        Assert.False(later.IsCompleted);
        time.AdjustUtc(TimeSpan.FromMinutes(2));
        held.Release();
        await first.WaitAsync(Bound);
        await FailureAsync(later, LatticeErrorEnum.OperationExpired, id);
        Assert.Single(provider.Receipts);
        Assert.Single(provider.Journal);
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_one_tick_window_is_checked_at_effects_handoff_and_never_interrupts_dispatched_effects(bool before)
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, time, value => id = value, TimeSpan.FromTicks(1));
        using var held = new HeldEngineCallback();
        if (before)
        {
            provider.Admitting = _ => held.HoldAsync();
        }
        else
        {
            provider.Committing = _ => held.HoldAsync();
        }

        var write = master.Set("Piece").DeleteAsync(1L).AsTask();
        await held.ReachedAsync(write);
        time.Advance(TimeSpan.FromTicks(1));
        held.Release();
        if (before)
        {
            await FailureAsync(write, LatticeErrorEnum.OperationExpired, id);
            Assert.Empty(provider.Commits);
            Assert.Equal(LatticeOperationStateEnum.Pending, provider.Receipts[id].State);
        }
        else
        {
            Assert.Equal(id, (await write.WaitAsync(Bound)).OperationId);
            Assert.Single(provider.Journal);
        }

        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(id)).State);
    }

    [Theory(Skip = PersistenceSkip.DurableCommit)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_established_history_cannot_reopen_with_missing_or_damaged_admission_state(bool missing)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        await master.Set("Piece").DeleteAsync(1L);
        await master.CloseAsync();

        var state = provider.Head.AdmissionState.ToArray();
        state[^1] ^= 1;
        provider.Head = provider.Head with { AdmissionState = missing ? default : state };
        var error = await Assert.ThrowsAsync<LatticeException>(() => LatticeDatabase.OpenAsync(provider.Options()).AsTask());
        Assert.Equal(LatticeErrorEnum.Unavailable, error.Error);
        Assert.True(provider.Released);
    }
}
