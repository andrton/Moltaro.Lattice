using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// A checkpoint that fails shows in the local status of the master (LatticeDatabaseStatus.CheckpointFailures)
// and harms no write: writes go on, and the count returns to zero once a checkpoint succeeds.
public sealed class CheckpointFailureTests
{
    [Fact(Skip = FailureAndLeadership.NotImplemented)]
    public async Task A_failing_checkpoint_shows_in_the_local_status_while_writes_go_on_and_clears_once_one_succeeds()
    {
        var failing = true;
        var provider = new ControlledProvider
        {
            Saving = (_, _) => Volatile.Read(ref failing)
                ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the save.")
                : Task.CompletedTask,
        };
        var time = new ControlledTime();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            OpenTimeout = Bound,
            CheckpointJournalBytes = 1,
            CheckpointAge = TimeSpan.FromDays(1),
        }, new EngineTestInputs { CheckpointTime = time });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(0, master.GetLocalStatus().CheckpointFailures);
        var pieces = master.Set<PieceSchema.Piece>();

        var arms = time.ArmCount;
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        await Replication.Eventually.HoldsAsync(() => master.GetLocalStatus().CheckpointFailures == 1,
            "The failed checkpoint did not show in the status.");

        // The pause before the next attempt is armed; a write meanwhile commits as usual.
        await Replication.Eventually.HoldsAsync(() => time.ArmCount > arms, "The checkpoint did not pause before its next attempt.");
        arms = time.ArmCount;
        Assert.Equal(2UL, (await pieces.InsertAsync(PieceSchema.Of(2, 4))).Position.Sequence);
        time.Advance(TimeSpan.FromMilliseconds(100));
        time.DeliverDueTimers();
        await Replication.Eventually.HoldsAsync(() => master.GetLocalStatus().CheckpointFailures == 2,
            "The second failed checkpoint did not show in the status.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Empty(provider.Moves);

        await Replication.Eventually.HoldsAsync(() => time.ArmCount > arms, "The checkpoint did not pause before its next attempt.");
        Volatile.Write(ref failing, false);
        time.Advance(TimeSpan.FromMilliseconds(200));
        time.DeliverDueTimers();
        await Replication.Eventually.HoldsAsync(() => master.GetLocalStatus().CheckpointFailures == 0,
            "A checkpoint that succeeded did not clear the count.");
        Assert.Equal([2UL], provider.Moves);
        Assert.Equal(2, provider.Base.Count);
    }

    [Fact(Skip = FailureAndLeadership.NotImplemented)]
    public async Task Only_a_ready_durable_master_reports_checkpoint_failures()
    {
        await using var memory = await PieceSchema.OpenAsync();
        Assert.Null(memory.GetLocalStatus().CheckpointFailures);

        var provider = new ControlledProvider();
        var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema);
        Assert.Equal(0, master.GetLocalStatus().CheckpointFailures);
        await master.CloseAsync();
        Assert.Null(master.GetLocalStatus().CheckpointFailures);
    }
}
