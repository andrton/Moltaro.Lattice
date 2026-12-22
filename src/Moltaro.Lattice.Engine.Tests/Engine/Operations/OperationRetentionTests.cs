using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.Engine.Tests.Engine.Operations.OperationMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations;

public sealed class OperationRetentionTests
{
    [Theory]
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

    [Fact]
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
        var admitted = new List<LatticeWriteResult>();
        foreach (var id in unused)
        {
            var result = await items.DeleteAsync(1L, id);
            Assert.Equal(id, result.OperationId);
            admitted.Add(result);
        }

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(first, await items.DeleteAsync(1L, first.OperationId));
        Assert.Equal(second, await items.DeleteAsync(1L, second.OperationId));

        time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
        foreach (var result in admitted)
        {
            Assert.Equal(result, await items.DeleteAsync(1L, result.OperationId));
        }

        time.Advance(TimeSpan.FromTicks(1));
        foreach (var result in admitted)
        {
            await ExpectExpiredAsync(node, result.OperationId, 1L);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task A_new_id_of_a_closed_generation_is_admitted_until_the_end_of_its_window_and_refused_at_it(int ticks)
    {
        var time = new ControlledTime();
        await using var node = await OperationMaster.OpenAsync(time);
        var items = node.Set("Piece");
        var id = (await items.DeleteAsync(1L)).OperationId;
        var unused = new LatticeOperationId(id.History, id.Generation, Guid.NewGuid());
        time.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromTicks(ticks));
        Assert.NotEqual(id.Generation, (await items.DeleteAsync(3L)).OperationId.Generation);
        if (ticks < 0)
        {
            Assert.Equal(LatticeOperationStateEnum.Unknown, (await node.GetOperationStatusAsync(unused)).State);
            Assert.Equal(unused, (await items.DeleteAsync(2L, unused)).OperationId);
        }
        else
        {
            await ExpectExpiredAsync(node, unused, 2L);
        }
    }

    [Fact]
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
        Assert.Equal(first, await items.DeleteAsync(1L, first.OperationId));
        time.Advance(TimeSpan.FromTicks(1));
        await ExpectExpiredAsync(node, first.OperationId, 1L);
        time.Advance(TimeSpan.FromTicks(1));
        Assert.True(node.TryRunMaintenanceTurn());
        time.AdjustUtc(TimeSpan.FromMinutes(-15));
        await ExpectExpiredAsync(node, first.OperationId, 1L);
    }

    [Fact]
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
        var mismatch = await Assert.ThrowsAsync<LatticeException>(() =>
            items.InsertAsync(PieceSchema.Of(1, 9), id).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationConflict, mismatch.Error);
        Assert.Equal(before, node.Position);
        var result = await items.InsertAsync(PieceSchema.Of(1, 8), id);
        Assert.Equal(id, result.OperationId);
        Assert.Equal(result, (await node.GetOperationStatusAsync(id)).Result);
        time.Advance(TimeSpan.FromMinutes(13));
        Assert.Equal(LatticeOperationStateEnum.Expired, (await node.GetOperationStatusAsync(id)).State);
    }

    [Fact]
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
