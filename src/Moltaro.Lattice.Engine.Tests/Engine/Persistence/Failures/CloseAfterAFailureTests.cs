using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures;

// The close of a Durable master, and the fault before it, run every step, whatever became of the one before, and the close
// reports the first failure (docs/design/milestone-1-engine-contract.md, "After a mark"). A step left out would
// keep the application waiting and the store from the next master.
public sealed class CloseAfterAFailureTests
{
    private readonly ControlledProvider _provider = new();
    private readonly CountingNativeAllocator _allocator = new();
    private readonly InvalidOperationException _failure = new("The test failed this step.");

    // The database is Closed already, and the call has all of its other steps before it.
    [Fact]
    public async Task A_close_one_of_whose_first_steps_fails_reports_that_failure_and_leaves_nothing_behind()
    {
        var master = await OpenAsync(new EngineTestInputs
        {
            Allocator = _allocator,
            AfterCloseStatePublication = () => throw _failure,
            DisableBackgroundMaintenance = true,
        });

        await ExpectClosedAsync(master);
    }

    // A step of the fault fails after it, and so does the end of the store, which the close does not report.
    [Fact]
    public async Task A_close_after_the_own_work_of_the_master_on_its_store_has_failed_reports_that_failure_and_leaves_nothing_behind()
    {
        var leadership = new ControlledTime();
        var master = await OpenAsync(new EngineTestInputs
        {
            Allocator = _allocator,
            LeadershipTime = leadership,
            BeforeFaultNotification = () => throw new InvalidOperationException("The test failed a step of the fault too."),
            BeforeStoreEnds = () => throw new InvalidOperationException("The test failed the end of the store too."),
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

    // A Faulted master ends its store by itself, before the close does, and lets it go whatever became of that end.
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
            await ExpectReleasedByItselfAsync();
        }

        await ExpectClosedAsync(master);
    }

    [Fact]
    public async Task A_fault_one_of_whose_steps_fails_gives_every_write_its_outcome_and_lets_the_store_go_and_the_close_reports_that_failure()
    {
        var master = await OpenAsync(new EngineTestInputs
        {
            Allocator = _allocator,
            BeforeFaultNotification = () => throw _failure,
            DisableBackgroundMaintenance = true,
        });

        await ExpectOutcomesOfAFaultAsync(master);

        await ExpectReleasedByItselfAsync();
        await ExpectClosedAsync(master);
    }

    // The release begins with a look at the clock of the close.
    [Fact]
    public async Task A_fault_that_could_not_begin_to_release_the_store_gives_every_write_its_outcome_and_the_close_releases_the_store()
    {
        var delivery = new ControlledTime();
        var master = await OpenAsync(new EngineTestInputs
        {
            Allocator = _allocator,
            DeliveryTime = delivery,
            BeforeFaultNotification = () => delivery.BeforeNextTimestamp(() => throw _failure),
            DisableBackgroundMaintenance = true,
        });

        await ExpectOutcomesOfAFaultAsync(master);

        await ExpectClosedAsync(master);
    }

    private async Task<EngineDatabase> OpenAsync(EngineTestInputs inputs)
    {
        var master = EngineDatabase.Create(_provider.Options(PieceSchema.Schema), inputs);
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }

    // The master faults with the publication of the first write. One hold of the lock of the writes decides both, and their
    // outcomes are given after the steps of the fault.
    private async Task ExpectOutcomesOfAFaultAsync(EngineDatabase master)
    {
        using var held = new HeldEngineCallback();
        _provider.Committing = _ => held.HoldAsync();
        var published = InsertAsync(master, 1);
        await held.ReachedAsync(published);
        _provider.Committing = null;
        var behind = InsertAsync(master, 2);
        await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 2, "The second write does not wait behind the first.");
        master.ArmFault(EngineFaultPointEnum.BeforePublication);

        held.Release();

        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, Assert.IsType<LatticeException>(await Eventually.EndsAsync(published)).Error);
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(await Eventually.EndsAsync(behind)).Error);
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, master.State);
    }

    private static Task InsertAsync(EngineDatabase master, long id) =>
        master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, name: 8)).AsTask();

    private Task ExpectReleasedByItselfAsync() =>
        Eventually.HoldsAsync(() => _provider.Released, "The Faulted master did not let its store go.");

    private async Task ExpectClosedAsync(EngineDatabase master)
    {
        Assert.Same(_failure, await Eventually.EndsAsync(master.CloseAsync().AsTask(), "the close of the master"));
        _allocator.ExpectEverythingReturned();
        Assert.Equal(1, _provider.CloseCalls);
        await using var next = await DurableMaster.OpenAsync(_provider);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, next.State);
    }
}
