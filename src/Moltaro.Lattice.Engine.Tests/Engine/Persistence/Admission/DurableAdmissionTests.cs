using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Admission;

public sealed class DurableAdmissionTests
{
    [Theory]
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

        // The generation starts at the open, so its window of 15 minutes ends before the receipt's.
        time.Advance(TimeSpan.FromSeconds(30));
        var original = await master.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound);
        var first = original.OperationId;
        var unused = new LatticeOperationId(first.History, first.Generation, Guid.NewGuid());
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        time.Advance(TimeSpan.FromSeconds(870) + TimeSpan.FromTicks(ticks));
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
            ? next.Set<PieceSchema.Piece>().DeleteAsync(1L, id)
            : next.Set("Piece").DeleteAsync(1L, id);
    }

    [Fact]
    public async Task Generation_rotation_is_durable_before_the_id_is_issued()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var states = new List<byte[]>();
        await using var master = await OpenAsync(provider, time, _ => states.Add(provider.Head.AdmissionState.ToArray()));
        var pieces = master.Set("Piece");
        var first = await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        Assert.NotEmpty(states[0]);
        var confirmed = provider.Head.AdmissionState.ToArray();
        time.Advance(TimeSpan.FromMinutes(1));
        var second = await pieces.DeleteAsync(2L).AsTask().WaitAsync(Bound);
        Assert.Equal(first.OperationId.Generation + 1, second.OperationId.Generation);
        Assert.NotEqual(confirmed, states[1]);
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        await using var reopened = await OpenAsync(provider, time);
        Assert.Equal(second.OperationId.Generation, (await reopened.Set("Piece").DeleteAsync(3L).AsTask().WaitAsync(Bound)).OperationId.Generation);
    }

    [Fact]
    public async Task A_new_window_applies_only_to_new_generations_and_shortens_neither_old_receipts_nor_old_windows()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, time);
        var first = await master.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound);
        time.Advance(TimeSpan.FromMinutes(1));
        var second = await master.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound);
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        await using var next = await OpenAsync(provider, time, retention: TimeSpan.FromTicks(1));
        var items = next.Set("Piece");
        var fresh = await items.DeleteAsync(1L).AsTask().WaitAsync(Bound);
        var admission = provider.Receipts[fresh.OperationId].Admission;
        Assert.True(fresh.OperationId.Generation > second.OperationId.Generation);
        Assert.Equal(time.GetUtcNow(), admission.AdmittedAt);
        Assert.Equal(time.GetUtcNow().AddTicks(1), admission.ExpiresAt);
        time.Advance(TimeSpan.FromTicks(1));
        foreach (var original in new[] { first, second })
        {
            var id = original.OperationId;
            var unused = new LatticeOperationId(id.History, id.Generation, Guid.NewGuid());
            Assert.Equal(unused, (await items.DeleteAsync(1L, unused).AsTask().WaitAsync(Bound)).OperationId);
            var late = provider.Receipts[unused].Admission;
            Assert.Equal(TimeSpan.FromMinutes(15), late.ExpiresAt - late.AdmittedAt);
            Assert.Equal(original, await items.DeleteAsync(1L, id).AsTask().WaitAsync(Bound));
        }

        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(fresh.OperationId).AsTask().WaitAsync(Bound)).State);
        await next.CloseAsync().AsTask().WaitAsync(Bound);

        time.AdjustUtc(TimeSpan.FromMinutes(-2));
        await using var restarted = await OpenAsync(provider, time);
        Assert.Equal(LatticeOperationStateEnum.Expired, (await restarted.GetOperationStatusAsync(fresh.OperationId).AsTask().WaitAsync(Bound)).State);
        await FailureAsync(restarted.Set("Piece").DeleteAsync(1L, fresh.OperationId).AsTask(),
            LatticeErrorEnum.OperationExpired, fresh.OperationId);
        Assert.Equal(first, (await restarted.GetOperationStatusAsync(first.OperationId).AsTask().WaitAsync(Bound)).Result);
        Assert.Equal(5, provider.Journal.Count);
    }

    [Fact]
    public async Task An_expiry_observed_by_status_alone_survives_a_clock_reversal_and_restart()
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider, time, retention: TimeSpan.FromTicks(1));
        var result = await master.Set("Piece").DeleteAsync(1L).AsTask().WaitAsync(Bound);
        Assert.Equal(result, (await master.GetOperationStatusAsync(result.OperationId).AsTask().WaitAsync(Bound)).Result);
        var previous = provider.Head.AdmissionState.ToArray();
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(result.OperationId).AsTask().WaitAsync(Bound)).State);
        Assert.NotEqual(previous, provider.Head.AdmissionState.ToArray());
        await master.CloseAsync().AsTask().WaitAsync(Bound);

        time.AdjustUtc(TimeSpan.FromMinutes(-1));
        await using var next = await OpenAsync(provider, time, retention: TimeSpan.FromTicks(1));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await next.GetOperationStatusAsync(result.OperationId).AsTask().WaitAsync(Bound)).State);
        await FailureAsync(next.Set("Piece").DeleteAsync(1L, result.OperationId).AsTask(),
            LatticeErrorEnum.OperationExpired, result.OperationId);
        Assert.Single(provider.Commits);
    }

    [Fact]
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
        var later = pieces.DeleteAsync(2L, id).AsTask();
        Assert.False(later.IsCompleted);
        time.AdjustUtc(TimeSpan.FromMinutes(15));
        held.Release();
        await first.WaitAsync(Bound);
        await FailureAsync(later, LatticeErrorEnum.OperationExpired, id);
        Assert.Single(provider.Receipts);
        Assert.Single(provider.Journal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_one_tick_window_starts_at_the_commit_of_its_group_and_never_interrupts_dispatched_effects(bool queued)
    {
        var time = new ControlledTime();
        var provider = new ControlledProvider();
        var id = default(LatticeOperationId);
        await using var master = await OpenAsync(provider, time, value => id = value, TimeSpan.FromTicks(1));
        using var held = new HeldEngineCallback();
        provider.Committing = _ => held.HoldAsync();
        var pieces = master.Set("Piece");
        var first = pieces.DeleteAsync(1L).AsTask();
        await held.ReachedAsync(first);
        var write = queued ? pieces.DeleteAsync(2L).AsTask() : first;
        provider.Committing = null;
        time.Advance(TimeSpan.FromTicks(1));
        held.Release();

        Assert.Equal(id, (await write.WaitAsync(Bound)).OperationId);
        await first.WaitAsync(Bound);
        Assert.Equal(queued ? 2 : 1, provider.Journal.Count);
        if (queued)
        {
            Assert.Equal(time.GetUtcNow(), provider.Receipts[id].Admission.AdmittedAt);
            Assert.Equal(LatticeOperationStateEnum.Committed, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
            time.Advance(TimeSpan.FromTicks(1));
        }

        Assert.Equal(LatticeOperationStateEnum.Expired, (await master.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound)).State);
    }

    [Theory]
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
