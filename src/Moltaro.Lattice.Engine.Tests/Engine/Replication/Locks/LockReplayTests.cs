using Moltaro.Lattice.Engine.Tests.Engine.Operations;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockReplayTests
{
    [Fact]
    public async Task A_receipted_delete_replays_at_a_full_master_while_an_earlier_delete_still_prevents_release()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: TimeSpan.FromHours(1));
        var records = nodes.Child.Set<PieceSchema.Piece>();
        var original = await records.DeleteAsync(5L).AsTask().WaitAsync(Bound);
        await WaitForAcknowledgementAsync(nodes.Master);
        var owner = await nodes.Child.Locks.AcquireExclusiveAsync(Team);
        using var full = LoadRoom.Leave(nodes.Master, 0);
        using var cancel = new CancellationTokenSource();
        var local = await OperationMaster.FillUntilWaitingAsync(nodes.Master.Set<PieceSchema.Piece>(), cancel.Token);
        try
        {
            await Eventually.HoldsAsync(() => nodes.Time.ArmedTimers > 0, "The local delete never waited for admission.");
            var before = nodes.Time.ArmCount;
            var waiting = records.DeleteAsync(6L).AsTask();
            await nodes.ExpectDeadlineArmedAsync(waiting, before);
            var arms = nodes.Time.ArmCount;

            var replay = records.DeleteAsync(5L, LatticeSession.ForRetry(original.OperationId)).AsTask();
            await Eventually.HoldsAsync(() => replay.IsCompleted || nodes.Master.Budget.HasWaiter,
                "The full master neither replied nor began to wait for the request.");
            Assert.False(nodes.Master.Budget.HasWaiter, "An in-place retry waited for a copy of the request.");
            Assert.Equal(original, await replay.WaitAsync(Bound));
            Assert.Equal(arms, nodes.Time.ArmCount);
            Assert.False(waiting.IsCompleted);

            var release = owner.DisposeAsync().AsTask();
            var status = await nodes.Child.GetOperationStatusAsync(original.OperationId).AsTask().WaitAsync(Bound);
            Assert.Equal(LatticeOperationStateEnum.Committed, status.State);
            Assert.False(release.IsCompleted);
            Assert.Null(await nodes.Master.Locks.TryAcquireSharedAsync(Team));
            await nodes.ExpectEndedAtTheDeadlineAsync(waiting);
            await release.WaitAsync(Bound);
            Assert.False(local.IsCompleted);
        }
        finally
        {
            await cancel.CancelAsync();
            Advance(nodes.Time, ForwardingNodes.Deadline);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.WaitAsync(Bound));
    }
}
