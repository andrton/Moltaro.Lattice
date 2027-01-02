using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A Durable master confirms its leadership at LatticeDatabaseOptions.LeadershipCheckInterval even when nobody
// writes to it. A master whose session ended takes the leadership back within the storage recovery wait when
// the leadership number is still its own; a master whose store another master took faults and stops answering.
public sealed class LeadershipCheckTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task With_nobody_writing_the_master_checks_at_the_interval_and_faults_once_another_master_took_the_store()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, leadership: leadership, interval: Interval);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(TestWait.Bound);
        await Eventually.HoldsAsync(() => leadership.ArmCount > 0, "The master armed no check of its leadership.");
        provider.Confirming = _ => Task.FromResult(false);

        leadership.Advance(Interval - Tick);
        leadership.DeliverDueTimers();
        Assert.Equal(0, provider.Confirmations);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        leadership.Advance(Tick);
        leadership.DeliverDueTimers();
        await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted,
            "The master did not fault after another master took its store.");
        Assert.Equal(1, provider.Confirmations);
        var refused = Assert.Throws<LatticeException>(() => master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    [Fact]
    public async Task A_master_whose_session_ended_takes_the_leadership_back_while_the_number_is_its_own_and_goes_on()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, leadership: leadership, interval: Interval);
        await Eventually.HoldsAsync(() => leadership.ArmCount > 0, "The master armed no check of its leadership.");
        var unreachable = 2;
        provider.Confirming = _ => unreachable-- > 0
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.")
            : Task.FromResult(true);

        var arms = leadership.ArmCount;
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await Eventually.HoldsAsync(() => provider.Confirmations > 0, "The master did not check its leadership.");
        var back = Task.Run(async () =>
        {
            await Eventually.HoldsAsync(() => provider.Confirmations == 3, "The master did not take its leadership back.");
        });
        await DriveAsync(leadership, arms, back, TimeSpan.FromSeconds(1));
        await back;

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(1UL, (await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(TestWait.Bound)).Position.Sequence);
    }

    [Fact]
    public async Task A_master_that_cannot_take_its_leadership_back_within_the_recovery_wait_faults_and_refuses_the_writes_that_waited()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        var recovery = TimeSpan.FromSeconds(10);
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add, leadership: leadership, recovery: recovery,
            interval: Interval);
        await Eventually.HoldsAsync(() => leadership.ArmCount > 0, "The master armed no check of its leadership.");
        provider.Confirming = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.");

        var arms = leadership.ArmCount;
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await Eventually.HoldsAsync(() => provider.Confirmations > 0, "The master did not check its leadership.");
        var waiting = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var waited = await DriveAsync(leadership, arms, waiting, TimeSpan.FromSeconds(1));

        Assert.InRange(waited, recovery - TimeSpan.FromSeconds(1), recovery + TimeSpan.FromSeconds(1));
        await FailureAsync(waiting, LatticeErrorEnum.Unavailable, ids[0]);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Empty(provider.Commits);
        Assert.Empty(provider.Receipts);
    }

    // The store refuses the commit of the rotation, as on a full disk, and goes on confirming the leadership. It was not
    // away, so the rotation waits its generation duration (docs/design/operation-retry-protocol.md).
    [Fact]
    public async Task A_rotation_the_store_refuses_is_tried_again_a_generation_later_however_often_the_leadership_is_checked()
    {
        const int Checks = 5;
        var provider = new ControlledProvider();
        var time = new ControlledTime();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, time, leadership: leadership, interval: Interval);
        var commits = provider.StateCommits;
        provider.Committing = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The disk is full.");

        await RotateAsync(attempts: 1);
        for (var check = 1; check <= Checks; check++)
        {
            await leadership.AdvanceOnceArmedAsync(Interval, Interval);
            await Eventually.HoldsAsync(() => provider.Confirmations == check, "The master did not check its leadership.");
            await WatchingAsync(leadership, waits: 1);
        }

        // Neither the check nor the refused attempt is under way, so what waits on this clock is the rotation and the retirement.
        await WatchingAsync(time);
        await RotateAsync(attempts: 2);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        async Task RotateAsync(int attempts)
        {
            time.Advance(WriteCoordinator.GenerationDuration);
            time.DeliverDueTimers();
            await Eventually.HoldsAsync(() => provider.StateCommits >= commits + attempts, "The master did not try the rotation.");
            Assert.Equal(commits + attempts, provider.StateCommits);
        }
    }
}
