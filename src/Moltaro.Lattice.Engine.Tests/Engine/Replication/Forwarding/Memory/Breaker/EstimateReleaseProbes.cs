using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory.Breaker;

// Probes of the breaker, target 2: the estimate of a forwarded write, and what the write takes beside it, is
// released exactly once (the brief, step 2, "The estimate": "The estimate is released once, when the write
// completes"; storage-and-maintenance.md, "The balance"). After each end the master is at rest
// (HeldInventory.ExpectAtRest), or, after a close, every native byte is returned and no wait is left.
public sealed class EstimateReleaseProbes
{
    // Far beyond the deadline of a forwarded delete.
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromHours(1);

    // The room left holds the decoded command of the update, charged before it registers, and the record of the
    // outcomes of that command, not its estimate: the record is made at its first try and its receipt keeps it after
    // the deadline, a transient end. Repeated with its operation ID, the update resumes with that record, commits once,
    // and a third call replays it.
    [Fact]
    public async Task A_forwarded_update_withdrawn_at_its_deadline_and_repeated_with_its_operation_ID_commits_once_and_charges_its_record_once()
    {
        await using var nodes = await ForwardingNodes.OpenAsync();
        var master = nodes.Master;
        var pieces = nodes.Child.Set<PieceSchema.Piece>();
        using var read = await nodes.HoldRetiredMemoryAsync();
        var position = master.Position;
        var arms = nodes.Time.ArmCount;

        var room = MemoryBudget.ArrayBytes<UpdateCommand>(1) + MemoryBudget.ArrayBytes<byte>(UpdateOutcome.BitmapLength(1));
        using (nodes.LeaveAtNextRequestFrame(room))
        {
            var waits = RefusedWriteWait.Begins(master);
            var first = Update(pieces).CommitAsync().AsTask();
            await RefusedWriteWait.ExpectWaitingAsync(waits, first);
            await nodes.ExpectDeadlineArmedAsync(first, arms);
            await nodes.ExpectEndedAtTheDeadlineAsync(first, () => master.Counters.QueuedWrites == 1);
        }

        var id = nodes.LastOperation;
        Assert.Equal(1L, await read.ReleaseAsync());
        Assert.Equal(position, master.Position);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        ExpectAtRest(master, nodes.Allocator);

        var written = await Update(pieces).CommitAsync(id).AsTask().WaitAsync(Bound);

        Assert.True(written.Changed);
        Assert.Equal(id, written.OperationId);
        Assert.Equal(position.Sequence + 1, written.Position.Sequence);
        Assert.Equal("updated", master.Set<PieceSchema.Piece>().Get(1L)?.Name);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        ExpectAtRest(master, nodes.Allocator);

        var replayed = await Update(pieces).CommitAsync(id).AsTask().WaitAsync(Bound);

        Assert.Equal(written, replayed);
        Assert.Equal(written.Position, master.Position);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        ExpectAtRest(master, nodes.Allocator);
    }

    // A forwarded delete waits for a place for its result while deletes made on the master take every place
    // (OperationMaster.FillUntilWaitingAsync). A reset of its connection leaves it waiting on the master until its
    // deadline, after which the master is at rest; a close of the master ends it with everything returned.
    [Theory]
    [InlineData("reset")]
    [InlineData("close")]
    public async Task Close_or_reset_during_a_forwarded_deletes_wait_for_a_slot_returns_the_charge_to_rest(string end)
    {
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: AdmissionTimeout, relay: true);
        var master = nodes.Master;
        var records = nodes.Child.Set<PieceSchema.Piece>();
        Assert.False((await records.DeleteAsync(5L).AsTask().WaitAsync(Bound)).Changed);
        using var cancellation = new CancellationTokenSource();
        var full = LeaveAbout(master, 0, out _);

        try
        {
            var local = await OperationMaster.FillUntilWaitingAsync(master.Set<PieceSchema.Piece>(), cancellation.Token);
            var filled = master.Position;
            await Eventually.HoldsAsync(() => nodes.Time.ArmedTimers > 0, "The delete made on the master armed no admission timer.");
            var arms = nodes.Time.ArmCount;

            var waiting = records.DeleteAsync(6L).AsTask();
            await nodes.ExpectDeadlineArmedAsync(waiting, arms);

            if (end == "close")
            {
                await master.CloseAsync().AsTask().WaitAsync(Bound);
                await Record.ExceptionAsync(() => waiting.WaitAsync(Bound));
                await Record.ExceptionAsync(() => local.WaitAsync(Bound));
                full.Dispose();
                nodes.Allocator.ExpectEverythingReturned();
                Assert.False(master.Budget.HasWaiter, "A wait was left in the line of memory of the closed master.");
                return;
            }

            // The wait of the forwarded delete and the admission wait of the local one each hold a timer.
            var timers = nodes.Time.LiveTimers;
            nodes.Cut();
            await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
            nodes.Time.Advance(ForwardingNodes.Deadline);
            await Eventually.HoldsAsync(() =>
            {
                nodes.Time.DeliverDueTimers();
                return nodes.Time.LiveTimers < timers && nodes.HoldsNoConnection();
            }, "The master still holds the wait of the forwarded delete or the connection that was reset.");

            Assert.Equal(filled, master.Position);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.WaitAsync(Bound));
        }
        finally
        {
            full.Dispose();
        }

        Assert.Null(master.Set<PieceSchema.Piece>().Get(6L));
        master.ResetBudgetPeak();
        ExpectAtRest(master, nodes.Allocator);
    }

    private static LatticeUpdate Update(ILatticeSet<PieceSchema.Piece> pieces)
    {
        var update = pieces.CreateUpdate(1L);
        update.Assign("Name", "updated");
        return update;
    }
}
