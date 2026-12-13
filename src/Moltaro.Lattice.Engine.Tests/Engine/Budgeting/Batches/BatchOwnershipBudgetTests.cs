using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Batches;

public sealed class BatchOwnershipBudgetTests
{
    // A delete has no encoded root. Only the first member pays for the builder and unit.
    private const long Member = 1_280;
    private const long First = 640 + 2_048 + Member;

    [Theory(Skip = TestSupport.Memory.BatchDisposal.Pending)]
    [InlineData(false, First - 1, 0, 0L)]
    [InlineData(false, First, 1, First)]
    [InlineData(false, First + 1, 1, First)]
    [InlineData(true, Member - 1, 1, First)]
    [InlineData(true, Member, 2, First + Member)]
    [InlineData(true, Member + 1, 2, First + Member)]
    public async Task Disposal_immediately_returns_the_charge_for_accepted_deletes_even_after_a_refusal(
        bool second, long free, int count, long accepted)
    {
        await using var node = await OpenAsync(8L * Segment, new CountingNativeAllocator());
        var pieces = node.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 8));
        await pieces.InsertAsync(PieceSchema.Of(2, 8));
        var before = node.Position;
        var budget = node.Budget;
        var idle = budget.Charged;
        var batch = node.CreateWriteBatch();
        if (second)
        {
            batch.Delete<PieceSchema.Piece>(1L);
            Assert.Equal(idle + First, budget.Charged);
        }

        var held = budget.Limit - budget.Charged - free;
        budget.Reserve(held);
        try
        {
            Assert.Equal(free, budget.Limit - budget.Charged);
            if (free < (second ? Member : First))
            {
                ExpectMemory(Assert.Throws<LatticeException>(() => batch.Delete<PieceSchema.Piece>(2L)));
            }
            else
            {
                batch.Delete<PieceSchema.Piece>(2L);
            }

            Assert.Equal(count, batch.Count);
            Assert.Equal(idle + held + accepted, budget.Charged);
            batch.Dispose();
            Assert.Equal(count, batch.Count);
            Assert.Equal(idle + held, budget.Charged);

            // Only the empty case started one byte short of the first reservation.
            if (count == 0)
            {
                budget.Release(1);
                held--;
            }

            var next = node.CreateWriteBatch();
            next.Delete<PieceSchema.Piece>(1L);
            if (count == 2)
            {
                next.Delete<PieceSchema.Piece>(2L);
            }

            var reused = idle + held + Math.Max(First, accepted);
            Assert.Equal(reused, budget.Charged);
            batch.Dispose();
            Assert.Equal(reused, budget.Charged);
            next.Dispose();
            Assert.Equal(idle + held, budget.Charged);
            GC.KeepAlive(batch);
        }
        finally
        {
            budget.Release(held);
        }

        Assert.Equal(idle, budget.Charged);
        Assert.Equal(before, node.Position);
        Assert.NotNull(pieces.Get(1L));
        Assert.NotNull(pieces.Get(2L));
    }

    [Fact(Skip = TestSupport.Memory.BatchDisposal.Pending)]
    public async Task A_memory_refused_update_can_be_added_to_a_new_batch_after_abandoning_the_first()
    {
        await using var node = await OpenAsync(8L * Segment, new CountingNativeAllocator());
        var pieces = node.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 8));
        var before = node.Position;
        var update = pieces.CreateUpdate(1L);
        var command = update.Assign("Name", "new");
        var cost = BuilderEstimate + UpdateEstimate(node, update);
        var batch = node.CreateWriteBatch();
        var next = node.CreateWriteBatch();
        using (LeaveAbout(node, cost, out _))
        {
            var idle = node.Budget.Charged;
            batch.Delete<PieceSchema.Piece>(2L);
            ExpectMemory(Assert.Throws<LatticeException>(() => batch.Update(update)));
            Assert.Equal(1, batch.Count);
            Assert.Equal(idle + First, node.Budget.Charged);
            batch.Dispose();
            Assert.Equal(idle, node.Budget.Charged);
            Assert.Equal(1, batch.Count);
            Assert.Equal(before, node.Position);
            Assert.Throws<InvalidOperationException>(() => command.Changed);
            next.Update(update);
            Assert.Equal(idle + cost, node.Budget.Charged);
            Assert.Equal(1, next.Count);
        }

        await next.CommitAsync().AsTask().WaitAsync(Bound);
        Assert.True(command.Changed);
        next.Dispose();
        Assert.True(command.Changed);
        Assert.Equal(1, next.Count);
        Assert.Equal("new", pieces.Get(1L)?.Name);
        GC.KeepAlive(batch);
    }

    [Fact(Skip = TestSupport.Memory.BatchDisposal.Pending)]
    public async Task A_batch_can_be_disposed_after_close_without_charging_the_closed_instance()
    {
        await using var node = await OpenAsync(8L * Segment, new CountingNativeAllocator());
        var budget = node.Budget;
        var batch = node.CreateWriteBatch();
        batch.Delete<PieceSchema.Piece>(1L);
        await node.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(0, budget.Charged);

        batch.Dispose();
        batch.Dispose();
        Assert.Equal(1, batch.Count);
        Assert.Equal(0, budget.Charged);
    }

    [Fact]
    public async Task Creating_a_Ready_batch_still_succeeds_with_no_headroom_and_its_first_add_can_be_retried()
    {
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(8L * Segment, allocator);
        var position = node.Position;
        _ = ExpectAtRest(node, allocator);
        var piece = PieceSchema.Of(1, 8);
        using var holder = LeaveAbout(node, 0, out var left);

        var batch = node.CreateWriteBatch();
        Assert.Equal(0, batch.Count);
        Assert.Throws<ArgumentNullException>(() => batch.Insert<PieceSchema.Piece>(null!));
        ExpectMemory(Assert.Throws<LatticeException>(() => batch.Insert(piece)));
        Assert.Equal(0, batch.Count);
        Assert.Equal(position, node.Position);
        var full = ExpectAtRest(node, allocator);
        ExpectOwners(full, "HeldBudgetBacking");
        Assert.Equal(node.Counters.MemoryLimit - left, full.Charged);

        holder.Dispose();
        batch.Insert(piece);
        var committed = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(position.Sequence + 1, committed.Position.Sequence);
        Assert.Equal(committed.Position, node.Position);
        Assert.Equal(1L, node.Set<PieceSchema.Piece>().Get(1L)?.Id);
        ExpectAtRest(node, allocator);
    }

    [Fact]
    public async Task Repeated_refused_nested_snapshots_do_not_add_capacity_to_the_live_builder()
    {
        const long limit = 8L * Segment;
        const int room = 400;
        var allocator = new CountingNativeAllocator();
        await using var node = await OpenAsync(limit, allocator, schema: UpdateSchema.Schema);
        var batch = node.CreateWriteBatch();
        var kept = UpdateSchema.Item("kept");
        var estimates = BuilderEstimate + MemberEstimate(node, kept);
        batch.Insert(kept);
        _ = ExpectInFlight(node, allocator, estimates);
        var position = node.Position;
        var items = node.Set<UpdateItem>();
        var update = items.CreateUpdate("some key");
        update.MapSet("Options", "new", new UpdateHome { City = "Paris", Data = new byte[4_096] });
        using var holder = LeaveAbout(node, room, out _);
        var held = ExpectInFlight(node, allocator, estimates);

        for (var attempt = 0; attempt < 8; attempt++)
        {
            ExpectMemory(Assert.Throws<LatticeException>(() => batch.Update(update)));
            Assert.Equal(held.Charged, ExpectInFlight(node, allocator, estimates).Charged);
            Assert.Equal(1, batch.Count);
            Assert.Equal(1, update.Count);
        }

        Assert.Equal(position, node.Position);
        holder.Dispose();
        var written = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(written.Position, node.Position);
        Assert.NotNull(items.Get("kept"));
        ExpectAtRest(node, allocator);
    }

    private static void ExpectMemory(LatticeException failure)
    {
        Assert.Equal(LatticeErrorEnum.WriteRejected, failure.Error);
        Assert.Equal(LatticeLimitEnum.Memory, failure.Limit);
        Assert.Null(failure.OperationIndex);
    }
}
