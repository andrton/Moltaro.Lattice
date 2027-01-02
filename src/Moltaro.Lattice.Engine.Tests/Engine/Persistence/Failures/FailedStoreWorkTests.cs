using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// A Durable master confirms its leadership, rotates its generations and retires the expired ones until it closes. When one of
// the three can wait for its next round no more, nobody does that work again, so the master does not stay Ready without it.
public sealed class FailedStoreWorkTests
{
    private static readonly TimeSpan CheckInterval = new LatticeDatabaseOptions().LeadershipCheckInterval;

    [Theory]
    [InlineData(StoreWorkEnum.LeadershipCheck)]
    [InlineData(StoreWorkEnum.Rotation)]
    [InlineData(StoreWorkEnum.Retirement)]
    public async Task A_Ready_master_whose_own_work_on_its_store_cannot_wait_for_its_next_round_faults_and_lets_its_store_go_without_a_close(StoreWorkEnum work)
    {
        var operations = new ControlledTime();
        var leadership = new ControlledTime();
        var provider = new ControlledProvider();
        var master = EngineDatabase.Create(provider.Options(PieceSchema.Schema), new EngineTestInputs
        {
            OperationTime = operations,
            LeadershipTime = leadership,
            DisableBackgroundMaintenance = true,
        });
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            await DurableMaster.WatchingAsync(operations);
            await DurableMaster.WatchingAsync(leadership, waits: 1);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);

            // The turns and the calls of the rounds take timers of the same clock: that of a wait is told by its state, a
            // token for the rotation and a delay for the two others.
            var (clock, wait) = work == StoreWorkEnum.LeadershipCheck ? (leadership, CheckInterval) : (operations, WriteCoordinator.GenerationDuration);
            var failed = clock.FailNextTimerAsync(state => work == StoreWorkEnum.Rotation ? state is CancellationTokenSource : state is Task,
                new InvalidOperationException("The clock could make no timer."));
            clock.Advance(wait);
            var delivering = OwnThread.Run(clock.DeliverDueTimers);
            await failed.WaitAsync(Bound);

            await Eventually.HoldsAsync(() => master.State == LatticeDatabaseStateEnum.Faulted,
                () => $"The master is {master.State} and has ended its work on the store: {work}.");
            await Eventually.HoldsAsync(() => provider.Released, "The Faulted master did not let its store go.");
            Assert.Equal(1, provider.CloseCalls);
            await delivering.WaitAsync(Bound);
            await Eventually.EndsAsync(master.CloseAsync().AsTask(), "the close of the master");
        }
        finally
        {
            // Not waited for: after a failure above it may never end.
            _ = master.CloseAsync().AsTask();
        }
    }
}
