using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A Durable master confirms its leadership at LatticeDatabaseOptions.LeadershipCheckInterval even when nobody
// writes to it. A master whose session ended takes the leadership back within the storage recovery wait when
// the leadership number is still its own; a master whose store another master took faults and stops answering.
public sealed class LeadershipCheckTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    [Fact(Skip = FailureAndLeadership.NotImplemented)]
    public async Task With_nobody_writing_the_master_checks_at_the_interval_and_faults_once_another_master_took_the_store()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, leadership: leadership, interval: Interval);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
        await Replication.Eventually.HoldsAsync(() => leadership.ArmCount > 0, "The master armed no check of its leadership.");
        provider.Confirming = _ => Task.FromResult(false);

        leadership.Advance(Interval - TimeSpan.FromTicks(1));
        leadership.DeliverDueTimers();
        Assert.Equal(0, provider.Confirmations);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

        leadership.Advance(TimeSpan.FromTicks(1));
        leadership.DeliverDueTimers();
        await Replication.Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted,
            "The master did not fault after another master took its store.");
        Assert.Equal(1, provider.Confirmations);
        var refused = Assert.Throws<LatticeException>(() => master.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    [Fact(Skip = FailureAndLeadership.NotImplemented)]
    public async Task A_master_whose_session_ended_takes_the_leadership_back_while_the_number_is_its_own_and_goes_on()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        await using var master = await OpenAsync(provider, leadership: leadership, interval: Interval);
        await Replication.Eventually.HoldsAsync(() => leadership.ArmCount > 0, "The master armed no check of its leadership.");
        var unreachable = 2;
        provider.Confirming = _ => unreachable-- > 0
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.")
            : Task.FromResult(true);

        var arms = leadership.ArmCount;
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await Replication.Eventually.HoldsAsync(() => provider.Confirmations > 0, "The master did not check its leadership.");
        var back = Task.Run(async () =>
        {
            await Replication.Eventually.HoldsAsync(() => provider.Confirmations == 3, "The master did not take its leadership back.");
        });
        await DriveAsync(leadership, arms, back, TimeSpan.FromSeconds(1));
        await back;

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(1UL, (await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4))).Position.Sequence);
    }

    [Fact(Skip = FailureAndLeadership.NotImplemented)]
    public async Task A_master_that_cannot_take_its_leadership_back_within_the_recovery_wait_faults_and_refuses_the_writes_that_waited()
    {
        var provider = new ControlledProvider();
        var leadership = new ControlledTime();
        var recovery = TimeSpan.FromSeconds(10);
        var ids = new List<LatticeOperationId>();
        await using var master = await OpenAsync(provider, capture: ids.Add, leadership: leadership, recovery: recovery,
            interval: Interval);
        await Replication.Eventually.HoldsAsync(() => leadership.ArmCount > 0, "The master armed no check of its leadership.");
        provider.Confirming = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.");

        var arms = leadership.ArmCount;
        leadership.Advance(Interval);
        leadership.DeliverDueTimers();
        await Replication.Eventually.HoldsAsync(() => provider.Confirmations > 0, "The master did not check its leadership.");
        var waiting = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask();
        var waited = await DriveAsync(leadership, arms, waiting, TimeSpan.FromSeconds(1));

        Assert.InRange(waited, recovery - TimeSpan.FromSeconds(1), recovery + TimeSpan.FromSeconds(1));
        await FailureAsync(waiting, LatticeErrorEnum.Unavailable, ids[0]);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
        Assert.Empty(provider.Commits);
        Assert.Empty(provider.Receipts);
    }
}
