using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A single delete a child forwards to a master whose places for the results of deletes are all taken: a repeat
// whose result the master keeps replays it at once with no deadline armed; any other waits for a place until
// half of the time the call had left (docs/design/milestone-1-engine-contract.md, "A write through a child").
// A charged array leaves no room, and absent deletes made on the master take every place until one of them
// waits (OperationMaster.FillUntilWaitingAsync).
public sealed class ForwardedReceiptSlotTests
{
    // Far beyond the deadline of a forwarded delete.
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromHours(1);

    [Fact]
    public async Task A_repeated_forwarded_delete_with_a_receipt_takes_no_slot_and_replays_its_outcome_at_a_full_master_without_a_deadline()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: AdmissionTimeout);
        var records = nodes.Child.Set<PieceSchema.Piece>();
        var original = await records.DeleteAsync(5L).AsTask().WaitAsync(Bound);
        using var full = LeaveAbout(nodes.Master, 0, out _);
        using var cancellation = new CancellationTokenSource();
        var local = await OperationMaster.FillUntilWaitingAsync(nodes.Master.Set<PieceSchema.Piece>(), cancellation.Token);
        var arms = await ArmedAsync(nodes);

        var replayed = await records.DeleteAsync(5L, LatticeSession.ForRetry(original.OperationId)).AsTask().WaitAsync(Bound);

        Assert.Equal(original, replayed);
        Assert.Equal(arms, nodes.Time.ArmCount);
        Assert.False(local.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.WaitAsync(Bound));
    }

    // A write that changed nothing has a position of its own, so a withdrawn delete that ran later would move
    // the insert that follows it one position further.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forwarded_delete_waiting_for_a_slot_ends_Unavailable_at_half_its_time_left_and_the_child_keeps_its_master(bool repeated)
    {
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: AdmissionTimeout);
        var records = nodes.Child.Set<PieceSchema.Piece>();
        var original = await records.DeleteAsync(5L).AsTask().WaitAsync(Bound);
        var full = LeaveAbout(nodes.Master, 0, out _);
        using var cancellation = new CancellationTokenSource();
        LatticePosition filled;

        try
        {
            var local = await OperationMaster.FillUntilWaitingAsync(nodes.Master.Set<PieceSchema.Piece>(), cancellation.Token);
            filled = nodes.Master.Position;
            var arms = await ArmedAsync(nodes);

            // An ID of the open generation that the master never received.
            var unreceipted = new LatticeOperationId(original.OperationId.History, original.OperationId.Generation, Guid.NewGuid());
            var waiting = repeated
                ? records.DeleteAsync(6L, LatticeSession.ForRetry(unreceipted)).AsTask()
                : records.DeleteAsync(6L).AsTask();
            await nodes.ExpectDeadlineArmedAsync(waiting, arms);
            await nodes.ExpectEndedAtTheDeadlineAsync(waiting);

            Assert.Equal(filled, nodes.Master.Position);
            Assert.False(local.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.WaitAsync(Bound));
        }
        finally
        {
            full.Dispose();
        }

        // The deletes the master made while it was full took its reserve for one delete beyond the limit, by
        // design (docs/decisions/write-admission.md, Q70); what follows is measured from here.
        nodes.Master.ResetBudgetPeak();
        await nodes.ExpectTheChildKeptItsMasterAsync(7);
        Assert.Equal(filled.Sequence + 1, nodes.Master.Position.Sequence);
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

    // The arms of the operation clock once the delete made on the master waits with its admission timer armed.
    private static async Task<int> ArmedAsync(ForwardingNodes nodes)
    {
        await Eventually.HoldsAsync(() => nodes.Time.ArmedTimers > 0, "The delete made on the master armed no admission timer.");
        return nodes.Time.ArmCount;
    }
}
