using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A Durable master confirms its leadership, rotates its generations, retires the expired ones and saves its base until it
// closes. When one of these can wait for its next round no more, nobody does that work again, so the master does not stay
// Ready without it.
public sealed class FailedStoreWorkTests
{
    private static readonly TimeSpan CheckInterval = new LatticeDatabaseOptions().LeadershipCheckInterval;

    private readonly ControlledProvider _provider = new();

    [Theory]
    [InlineData(StoreWorkEnum.LeadershipCheck)]
    [InlineData(StoreWorkEnum.Rotation)]
    [InlineData(StoreWorkEnum.Retirement)]
    public async Task A_Ready_master_whose_own_work_on_its_store_cannot_wait_for_its_next_round_faults_and_lets_its_store_go_without_a_close(StoreWorkEnum work)
    {
        var operations = new ControlledTime();
        var leadership = new ControlledTime();
        await ExpectFaultAsync(new EngineTestInputs
        {
            OperationTime = operations,
            LeadershipTime = leadership,
            DisableBackgroundMaintenance = true,
        }, async _ =>
        {
            await DurableMaster.WatchingAsync(operations);
            await DurableMaster.WatchingAsync(leadership, waits: 1);

            // The turns and the calls of the rounds take timers of the same clock: that of a wait is told by its state, a
            // token for the rotation and a delay for the two others.
            var (clock, wait) = work == StoreWorkEnum.LeadershipCheck ? (leadership, CheckInterval) : (operations, WriteCoordinator.GenerationDuration);
            var failed = clock.FailNextTimerAsync(state => work == StoreWorkEnum.Rotation ? state is CancellationTokenSource : state is Task, NoTimer());
            clock.Advance(wait);
            var delivering = OwnThread.Run(clock.DeliverDueTimers);
            await failed.WaitAsync(Bound);
            return delivering;
        });
    }

    // With the first change that the base misses, the worker waits until that change is of age, by a token.
    [Fact]
    public async Task A_Ready_master_whose_checkpoints_cannot_wait_for_the_next_one_faults_and_lets_its_store_go_without_a_close()
    {
        var checkpoints = new ControlledTime();
        await ExpectFaultAsync(new EngineTestInputs
        {
            CheckpointTime = checkpoints,

            // The worker of the checkpoint runs only beside the maintenance, which waits here for the close.
            BeforeMaintenanceWait = closing => closing.WaitHandle.WaitOne(),
        }, async master =>
        {
            var failed = checkpoints.FailNextTimerAsync(state => state is CancellationTokenSource, NoTimer());
            var writing = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask();
            await failed.WaitAsync(Bound);
            return writing;
        });
    }

    // Fails a wait as the test says, which returns what of it may still run.
    private async Task ExpectFaultAsync(EngineTestInputs inputs, Func<EngineDatabase, Task<Task>> failAWait)
    {
        var master = EngineDatabase.Create(_provider.Options(PieceSchema.Schema), inputs);
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            var running = await failAWait(master);

            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted,
                () => $"The master is {master.State} and has ended its own work on the store.");
            await Eventually.HoldsAsync(() => _provider.Released, "The Faulted master did not let its store go.");
            Assert.Equal(1, _provider.CloseCalls);

            // The memory is as sure as before: nothing of the maintenance has failed.
            Assert.Equal(LatticeMaintenanceFailureEnum.None, master.GetLocalStatus().MaintenanceFailure);
            Assert.Null(await Eventually.EndsAsync(running));
            await Eventually.EndsAsync(master.CloseAsync().AsTask(), "the close of the master");
        }
        finally
        {
            // Not waited for: after a failure above it may never end.
            _ = master.CloseAsync().AsTask();
        }
    }

    private static InvalidOperationException NoTimer() => new("The clock could make no timer.");
}
