using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A forwarded write whose estimate fits only once retired memory is freed, while a read holds that memory,
// waits for the read in its resolution, off the connection it arrived on: the same child's status lookup is
// answered meanwhile, and the write commits once the read leaves. Its wait ends at half of the time it had
// left when the child sent it (docs/work/epic-1/decisions.md, "S33 the time a forwarded write has left"): it
// is then replied Unavailable, is not executed, and the child keeps its master. The read is held inside the
// protection (HeldRead) before the primary index of Piece grows, so it holds the tables the growth retires.
public sealed class HeldReadWaitTests
{
    private const long Waiting = 1_000;

    [Fact]
    public async Task A_forwarded_write_waiting_for_a_read_that_holds_retired_memory_commits_once_the_read_leaves_and_its_child_is_answered_meanwhile()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        using var read = await nodes.HoldRetiredMemoryAsync();
        using var room = nodes.LeaveAtNextRequestFrame(0);

        var waits = RefusedWriteWait.Begins(nodes.Master);
        var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
        await RefusedWriteWait.ExpectWaitingAsync(waits, writing);

        var status = await nodes.Child.GetOperationStatusAsync(nodes.LastOperation).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeOperationStateEnum.Pending, status.State);
        Assert.False(writing.IsCompleted);

        Assert.Equal(1L, await read.ReleaseAsync());
        var written = await writing.WaitAsync(Bound);

        Assert.True(written.Changed);
        Assert.Equal(Waiting, nodes.Master.Set<PieceSchema.Piece>().Get(Waiting)?.Id);
        Assert.Equal(Waiting, nodes.Child.Set<PieceSchema.Piece>().Get(Waiting)?.Id);
    }

    [Fact]
    public async Task A_forwarded_write_waiting_for_memory_ends_Unavailable_at_half_its_time_left_is_not_executed_and_the_child_keeps_its_master()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        using var read = await nodes.HoldRetiredMemoryAsync();
        var position = nodes.Master.Position;
        var arms = nodes.Time.ArmCount;

        using (nodes.LeaveAtNextRequestFrame(0))
        {
            var waits = RefusedWriteWait.Begins(nodes.Master);
            var writing = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Waiting, 8)).AsTask();
            await RefusedWriteWait.ExpectWaitingAsync(waits, writing);
            await nodes.ExpectDeadlineArmedAsync(writing, arms);

            await nodes.ExpectEndedAtTheDeadlineAsync(writing);
        }

        Assert.Equal(1L, await read.ReleaseAsync());
        Assert.Equal(position, nodes.Master.Position);
        await nodes.ExpectTheChildKeptItsMasterAsync(Waiting + 1);
        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(Waiting));
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }
}
