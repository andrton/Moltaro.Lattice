using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A single delete a child forwards to a master whose places for the results of deletes are all taken: a repeat
// whose result the master keeps replays it at once with no deadline armed; any other waits for a place until
// half of the time the call had left (docs/design/milestone-1-engine-contract.md, "A write through a child").
// A charged array leaves no room, and absent deletes made on the master take every place until one of them
// waits (OperationMaster.FillUntilWaitingAsync). A durable master keeps its places of admission and its reserve
// for one delete in its admissions (Writes.DurableAdmissions); a forwarded delete waits for either until the same
// deadline.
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

        ExpectPeakWithinTheReserve(nodes);
        await nodes.ExpectTheChildKeptItsMasterAsync(7);
        Assert.Equal(filled.Sequence + 1, nodes.Master.Position.Sequence);
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

    // Deletes made on the durable master take every place of admission, the first held inside its commit
    // (DurableMaster.FillAsync).
    [Fact]
    public async Task A_forwarded_delete_waiting_for_a_place_of_admission_on_a_durable_master_ends_Unavailable_at_half_its_time_left_and_the_child_keeps_its_master()
    {
        var store = new ControlledProvider();
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: AdmissionTimeout, store: store);
        using var held = new HeldEngineCallback();
        LatticeOperationId waited;

        try
        {
            var writes = await DurableMaster.FillAsync(nodes.Master, store, held);
            var arms = nodes.Time.ArmCount;
            var waiting = nodes.Child.Set<PieceSchema.Piece>().DeleteAsync(6L).AsTask();
            waited = nodes.LastOperation;
            await nodes.ExpectDeadlineArmedAsync(waiting, arms);
            await nodes.ExpectEndedAtTheDeadlineAsync(waiting);

            held.Release();
            await Task.WhenAll(writes).WaitAsync(Bound);
        }
        finally
        {
            held.Release();
        }

        var filled = nodes.Master.Position;
        await nodes.ExpectTheChildKeptItsMasterAsync(7);
        Assert.Equal(filled.Sequence + 1, nodes.Master.Position.Sequence);
        Assert.False(store.Receipts.ContainsKey(waited));
        nodes.ExpectAtRest();
    }

    // A delete made on the full durable master holds the reserve for one delete, its commit held, while the
    // forwarded delete waits for it.
    [Fact]
    public async Task A_forwarded_delete_waiting_for_the_reserve_of_a_durable_master_ends_Unavailable_at_half_its_time_left_and_the_child_keeps_its_master()
    {
        var store = new ControlledProvider();
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: AdmissionTimeout, store: store);
        await nodes.StoreAsync(1, 2);
        nodes.Master.DrainRetired();
        using var held = new HeldEngineCallback();
        var full = LeaveAbout(nodes.Master, 0, out _);
        Task<LatticeWriteResult> first;
        LatticeOperationId waited;

        try
        {
            store.Committing = _ => held.HoldAsync();
            first = nodes.Master.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask();
            await held.ReachedAsync(first);
            store.Committing = null;
            var arms = nodes.Time.ArmCount;

            var waiting = nodes.Child.Set<PieceSchema.Piece>().DeleteAsync(2L).AsTask();
            waited = nodes.LastOperation;
            await nodes.ExpectDeadlineArmedAsync(waiting, arms);
            await nodes.ExpectEndedAtTheDeadlineAsync(waiting);
        }
        finally
        {
            held.Release();
            full.Dispose();
        }

        Assert.True((await first.WaitAsync(Bound)).Changed);
        Assert.False(store.Receipts.ContainsKey(waited));
        Assert.Equal(2L, nodes.Master.Set<PieceSchema.Piece>().Get(2L)?.Id);
        ExpectPeakWithinTheReserve(nodes);
        await nodes.ExpectTheChildKeptItsMasterAsync(7);
        nodes.ExpectAtRest();
    }

    // The arms of the operation clock once the delete made on the master waits with its admission timer armed.
    private static async Task<int> ArmedAsync(ForwardingNodes nodes)
    {
        await Eventually.HoldsAsync(() => nodes.Time.ArmedTimers > 0, "The delete made on the master armed no admission timer.");
        return nodes.Time.ArmCount;
    }

    // The deletes the master made while it was full took its reserve for one delete beyond the limit, by design
    // (docs/decisions/write-admission.md, Q70), and no more; what follows is measured from here.
    private static void ExpectPeakWithinTheReserve(ForwardingNodes nodes)
    {
        Assert.InRange(nodes.Master.InspectHeld().Peak, 0, ForwardingNodes.Limit + DeleteReserve.Part(PieceSchema.Schema));
        nodes.Master.ResetBudgetPeak();
    }
}
