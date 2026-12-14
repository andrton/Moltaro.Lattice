using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations;

public sealed class OperationRetentionTests
{
    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task The_master_starts_issuing_the_next_generation_at_sixty_seconds(int ticks)
    {
        var time = new ControlledTime();
        await using var node = await OperationMaster.OpenAsync(time);
        var items = node.Set("Piece");
        var first = (await items.DeleteAsync(1L)).OperationId;
        time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromTicks(ticks));
        var next = (await items.DeleteAsync(2L)).OperationId;
        Assert.Equal(ticks < 0 ? first.Generation : first.Generation + 1, next.Generation);
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task A_new_window_closes_both_open_generations_and_preserves_every_previous_promise()
    {
        var time = new ControlledTime();
        await using var node = await OperationMaster.OpenAsync(time);
        var items = node.Set("Piece");
        var first = await items.DeleteAsync(1L);
        time.Advance(TimeSpan.FromMinutes(1));
        var second = await items.DeleteAsync(1L);
        Assert.NotEqual(first.OperationId.Generation, second.OperationId.Generation);
        var unused = new[] { first, second }.Select(result =>
            new LatticeOperationId(result.OperationId.History, result.OperationId.Generation, Guid.NewGuid())).ToArray();
        foreach (var id in unused)
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await node.GetOperationStatusAsync(id)).State);
        }

        node.ChangeOperationRetention(TimeSpan.FromSeconds(1));
        foreach (var id in unused)
        {
            await ExpectExpiredAsync(node, id, 1L);
        }

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(first, await items.DeleteAsync(1L, LatticeSession.ForRetry(first.OperationId)));
        Assert.Equal(second, await items.DeleteAsync(1L, LatticeSession.ForRetry(second.OperationId)));
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task An_attempt_delayed_before_admission_cannot_revive_a_competing_commit_in_an_open_generation()
    {
        var time = new ControlledTime();
        await using var node = await OperationMaster.OpenAsync(time, retention: TimeSpan.FromSeconds(1));
        var items = node.Set<PieceSchema.Piece>();
        var issued = (await items.DeleteAsync(0L)).OperationId;
        var id = new LatticeOperationId(issued.History, issued.Generation, Guid.NewGuid());
        var afterCreation = new LatticePosition(issued.History, node.Position.Sequence + 2);
        var retry = LatticeSession.ForRetry(id, new LatticeSession(afterCreation));
        var delayed = items.DeleteAsync(1L, retry).AsTask();
        Assert.False(delayed.IsCompleted);
        Assert.Equal(LatticeOperationStateEnum.Unknown, (await node.GetOperationStatusAsync(id)).State);
        Assert.False((await items.DeleteAsync(1L, LatticeSession.ForRetry(id))).Changed);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(node.TryRunMaintenanceTurn());
        Assert.Equal(afterCreation, (await items.InsertAsync(PieceSchema.Of(1, 8))).Position);
        var failure = await Assert.ThrowsAsync<LatticeException>(() => delayed.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationExpired, failure.Error);
        await ExpectExpiredAsync(node, id, 1L);
        Assert.NotNull(items.Get(1L));
    }

    [Theory(Skip = OperationTestSkips.NotImplemented)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_new_id_can_be_admitted_until_the_close_of_its_generation(int ticks)
    {
        var time = new ControlledTime();
        await using var node = await OperationMaster.OpenAsync(time);
        var items = node.Set("Piece");
        var original = await items.DeleteAsync(1L);
        var id = original.OperationId;
        var unused = new LatticeOperationId(id.History, id.Generation, Guid.NewGuid());
        time.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(ticks));
        if (ticks < 0)
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await node.GetOperationStatusAsync(unused)).State);
            Assert.Equal(unused, (await items.DeleteAsync(2L, LatticeSession.ForRetry(unused))).OperationId);
        }
        else
        {
            await ExpectExpiredAsync(node, unused, 2L);
        }

        Assert.Equal(original, await items.DeleteAsync(1L, LatticeSession.ForRetry(id)));
        Assert.NotEqual(id.Generation, (await items.DeleteAsync(3L)).OperationId.Generation);
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task A_new_window_does_not_change_an_earlier_promise_and_a_replay_cannot_extend_it()
    {
        var time = new ControlledTime();
        await using var node = await OperationMaster.OpenAsync(time);
        var items = node.Set("Piece");
        time.Advance(TimeSpan.FromSeconds(45));
        var first = await items.DeleteAsync(1L);
        node.ChangeOperationRetention(TimeSpan.FromSeconds(1));
        var second = await items.DeleteAsync(2L);
        Assert.NotEqual(first.OperationId.Generation, second.OperationId.Generation);

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(node.TryRunMaintenanceTurn());
        await ExpectExpiredAsync(node, second.OperationId, 2L);
        time.AdjustUtc(TimeSpan.FromSeconds(-1));
        await ExpectExpiredAsync(node, second.OperationId, 2L);
        time.AdjustUtc(TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        Assert.Equal(first, await items.DeleteAsync(1L, LatticeSession.ForRetry(first.OperationId)));
        time.Advance(TimeSpan.FromTicks(1));
        await ExpectExpiredAsync(node, first.OperationId, 1L);
        time.Advance(TimeSpan.FromTicks(1));
        Assert.True(node.TryRunMaintenanceTurn());
        time.AdjustUtc(TimeSpan.FromMinutes(-15));
        await ExpectExpiredAsync(node, first.OperationId, 1L);
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task A_memory_refusal_keeps_the_request_binding_and_can_resume_after_the_generation_closes()
    {
        var time = new ControlledTime();
        LatticeOperationId id = default;
        await using var node = await OperationMaster.OpenAsync(time, value => id = value);
        var items = node.Set<PieceSchema.Piece>();
        var before = node.Position;
        using (LeaveAbout(node, 0, out _))
        {
            await RefusedAsync(items.InsertAsync(PieceSchema.Of(1, 8)).AsTask(), LatticeLimitEnum.Memory);
        }

        Assert.True(id.IsValid);
        Assert.Equal(LatticeOperationStateEnum.Pending, (await node.GetOperationStatusAsync(id)).State);
        time.Advance(TimeSpan.FromMinutes(2));
        var retry = LatticeSession.ForRetry(id);
        var mismatch = await Assert.ThrowsAsync<LatticeException>(() =>
            items.InsertAsync(PieceSchema.Of(1, 9), retry).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationConflict, mismatch.Error);
        Assert.Equal(before, node.Position);
        var result = await items.InsertAsync(PieceSchema.Of(1, 8), retry);
        Assert.Equal(id, result.OperationId);
        Assert.Equal(result, (await node.GetOperationStatusAsync(id)).Result);
        time.Advance(TimeSpan.FromMinutes(13));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await node.GetOperationStatusAsync(id)).State);
    }

    [Fact(Skip = OperationTestSkips.NotImplemented)]
    public async Task Retained_no_op_receipts_grow_inside_the_budget_and_release_their_storage_after_expiry()
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        await using var node = await OperationMaster.OpenAsync(time, allocator: allocator);
        var items = node.Set("Piece");
        var first = await items.DeleteAsync(1L);
        var before = ExpectAtRest(node, allocator);
        for (var index = 0; index < 4096; index++)
        {
            await items.DeleteAsync(1L);
        }

        var full = ExpectAtRest(node, allocator);
        Assert.True(full.Charged > before.Charged);
        Assert.Equal(first, (await node.GetOperationStatusAsync(first.OperationId)).Result);
        time.Advance(TimeSpan.FromMinutes(15));
        for (var turn = 0; turn < 4097 && node.InspectHeld().Charged > before.Charged; turn++)
        {
            Assert.True(node.TryRunMaintenanceTurn());
        }

        Assert.Equal(before.Charged, ExpectAtRest(node, allocator).Charged);
        await ExpectExpiredAsync(node, first.OperationId, 1L);
    }
}
