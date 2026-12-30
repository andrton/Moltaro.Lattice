using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockTimeoutBoundaryTests
{
    [Fact]
    public async Task A_published_master_timeout_already_invalidates_grants_and_stops_admission_before_io_cancellation()
    {
        var silence = new ControlledTime();
        var applying = new ControlledTime();
        using var frozen = new HeldEngineCallback();
        var delay = new DelayedTransactions();
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        await using var relay = FrameRelay.Start(master.ListenUri!, delay.Pass);
        await using var child = await OpenChildAsync(relay.Address, new EngineTestInputs
        {
            // Apart: the silence passes while the wait for the position of a grant, seen by the timer it arms, has time left.
            SilenceTime = silence,
            PositionWaitTime = applying,
            AfterMasterTimeout = _ => frozen.Hold(),
        });
        var owner = await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = owner.LockLostToken;
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var arms = applying.ArmCount;
        var pending = child.Locks.AcquireSharedAsync("catch-up").AsTask();
        await Eventually.HoldsAsync(() => applying.ArmCount > arms, "The child did not wait for the grant position.");
        await AwaitReceiveAsync(silence);

        silence.Advance(DefaultTimeout);
        var timeout = Task.Run(silence.DeliverDueTimers);
        using (frozen)
        {
            // The timer only cancels the receive; the reader decides once that receive has ended, on another thread.
            await frozen.ReachedAsync(child.FollowingTask!);
            var status = child.GetLocalStatus();
            Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
            Assert.Equal(LatticeStatusReasonEnum.MasterTimeout, status.Reason);
            Assert.True(lost.IsCancellationRequested);
            await ErrorAsync(child.Locks.TryAcquireExclusiveAsync("late").AsTask(), LatticeErrorEnum.Unavailable);
            await ErrorAsync(pending, LatticeErrorEnum.Unavailable);
            await owner.DisposeAsync().AsTask().WaitAsync(Bound);
            Assert.False(frozen.HasContinued);
        }

        await timeout.WaitAsync(Bound);
        await child.FollowingTask!.WaitAsync(Bound);
        await using var next = await master.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
    }
}
