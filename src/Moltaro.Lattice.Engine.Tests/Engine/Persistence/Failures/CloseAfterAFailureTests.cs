using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// The close of a Durable master runs every step, whatever became of the one before, and reports the first failure
// (docs/design/milestone-1-engine-contract.md, "The close of the master"). A close that did not end would keep the
// application waiting and the store from the next master.
public sealed class CloseAfterAFailureTests
{
    private readonly ControlledProvider _provider = new();
    private readonly CountingNativeAllocator _allocator = new();
    private readonly InvalidOperationException _failure = new("The test failed this step.");

    [Fact]
    public async Task A_close_after_the_own_work_of_the_master_on_its_store_has_failed_reports_that_failure_and_leaves_nothing_behind()
    {
        var leadership = new ControlledTime();
        var master = await OpenAsync(new EngineTestInputs
        {
            Allocator = _allocator,
            LeadershipTime = leadership,
            DisableBackgroundMaintenance = true,
        });
        await DurableMaster.WatchingAsync(leadership, waits: 1);

        // The wait for the check after the next, a delay, which is the state of its timer.
        var failed = leadership.FailNextTimerAsync(state => state is Task, _failure);
        leadership.Advance(new LatticeDatabaseOptions().LeadershipCheckInterval);
        await OwnThread.Run(leadership.DeliverDueTimers).WaitAsync(Bound);
        await failed.WaitAsync(Bound);

        await ExpectClosedAsync(master);
    }

    // A Faulted master ends its store by itself, before the close does.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_close_whose_store_could_not_be_ended_reports_that_failure_and_leaves_nothing_behind(bool faulted)
    {
        var master = await OpenAsync(new EngineTestInputs
        {
            Allocator = _allocator,
            BeforeStoreEnds = () => throw _failure,
            DisableBackgroundMaintenance = true,
        });
        if (faulted)
        {
            await MasterFault.FaultAsync(master, id: 1);
        }

        await ExpectClosedAsync(master);
    }

    private async Task<EngineDatabase> OpenAsync(EngineTestInputs inputs)
    {
        var master = EngineDatabase.Create(_provider.Options(PieceSchema.Schema), inputs);
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }

    private async Task ExpectClosedAsync(EngineDatabase master)
    {
        Assert.Same(_failure, await Eventually.EndsAsync(master.CloseAsync().AsTask(), "the close of the master"));
        _allocator.ExpectEverythingReturned();
        Assert.Equal(1, _provider.CloseCalls);
        await using var next = await DurableMaster.OpenAsync(_provider);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, next.State);
    }
}
