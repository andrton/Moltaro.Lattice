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
    public async Task Repeated_in_place_timeouts_keep_the_grant_until_the_other_childs_original_publishes()
    {
        var storage = new HeldPersistence();
        var timeout = TimeSpan.FromSeconds(1);
        await using var nodes = await ForwardingNodes.OpenAsync(persistence: storage, admissionTimeout: timeout);
        await using var holder = await OpenChildAsync(nodes.Master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var owner = await holder.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        try
        {
            var original = nodes.Child.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask();
            await storage.NextAsync();
            var id = nodes.LastOperation;
            var pieces = holder.Set<PieceSchema.Piece>();
            Task release;
            using (LoadRoom.Leave(nodes.Master, 0))
            {
                for (var index = 0; index < 16; index++)
                {
                    var arms = nodes.Time.ArmCount;
                    var retry = pieces.DeleteAsync(1L, id).AsTask();
                    await nodes.ExpectDeadlineArmedAsync(retry, arms);
                    Advance(nodes.Time, timeout);
                    await ErrorAsync(retry, LatticeErrorEnum.IndeterminateOutcome);
                    Assert.False(nodes.Master.Budget.HasWaiter);
                }

                release = owner.DisposeAsync().AsTask();
                var status = await holder.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
                Assert.Equal(LatticeOperationStateEnum.Pending, status.State);
                Assert.False(release.IsCompleted);
                Assert.Null(await nodes.Master.Locks.TryAcquireSharedAsync(Team));
            }

            storage.ReleaseAll();
            await release.WaitAsync(Bound);
            await using var next = await holder.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
            Assert.Equal((await original.WaitAsync(Bound)).Position, holder.Position);
            Assert.Single(storage.Commits);
        }
        finally
        {
            storage.ReleaseAll();
            await owner.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task A_receipted_delete_replays_at_a_full_master_while_an_earlier_delete_still_prevents_release()
    {
        await using var nodes = await ForwardingNodes.OpenAsync(admissionTimeout: TimeSpan.FromHours(1));
        var records = nodes.Child.Set<PieceSchema.Piece>();
        var original = await records.DeleteAsync(5L).AsTask().WaitAsync(Bound);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        var owner = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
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

            var replay = records.DeleteAsync(5L, original.OperationId).AsTask();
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
