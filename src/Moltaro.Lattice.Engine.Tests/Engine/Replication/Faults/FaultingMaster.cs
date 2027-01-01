using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle.Precedence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Faults;

// A master of PieceSchema that becomes Faulted when the test says so and that nobody closes meanwhile. The clocks of its
// store and of its leadership move only here, for the fault. It gives its children longer than the bound of the tests, or
// the time a test gives, so that what ends within the bound did not end because its time was up.
internal sealed class FaultingMaster(FaultKindEnum kind) : IAsyncDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(7);

    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    private EngineDatabase? _master;

    private Task _delivering = Task.CompletedTask;

    // Of a Durable master.
    public ControlledProvider Store { get; } = new();

    // What a test that gives inputs of its own names as OperationTime and as LeadershipTime.
    public ControlledTime Operations { get; } = new();

    public ControlledTime Leadership { get; } = new();

    public async Task<EngineDatabase> OpenAsync(EngineTestInputs? inputs = null, Uri? address = null, TimeSpan? slowPeerTimeout = null,
        int loadLimit = 10)
    {
        var durable = kind != FaultKindEnum.FailedPublication;
        _master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = durable ? LatticePersistenceModeEnum.Durable : LatticePersistenceModeEnum.MemoryOnly,
            PersistenceProvider = durable ? Store : null,
            OpenTimeout = Bound,
            PersistenceAttemptTimeout = Attempt,
            LeadershipCheckInterval = CheckInterval,
            ListenUri = address ?? LoopbackAddresses.NextListenUri(),
            SlowPeerTimeout = slowPeerTimeout ?? ReplicationNodes.BeyondTheBound,
            ConcurrentChildLoadLimit = loadLimit,
        }, inputs ?? new EngineTestInputs
        {
            Time = TimeProvider.System,
            OperationTime = Operations,
            LeadershipTime = Leadership,
            DisableBackgroundMaintenance = true,
        });
        await ReplicationNodes.OpenListeningAsync(_master);

        if (durable)
        {
            await DurableMaster.WatchingAsync(Operations);
            await DurableMaster.WatchingAsync(Leadership, waits: 1);
        }

        return _master;
    }

    // The fault of its kind. A write of the key that it needs for that is never published.
    public async Task FaultAsync(long id)
    {
        switch (kind)
        {
            case FaultKindEnum.SilentStore:
                await LoseTheStoreAsync(id);
                break;
            case FaultKindEnum.ReplacedMaster:
                Store.Confirming = _ => Task.FromResult(false);
                await Eventually.HoldsAsync(() => Leadership.HasTimerDueIn(CheckInterval), "The master does not wait for its next check of the leadership.");
                Leadership.Advance(CheckInterval);

                // Not on the thread of the test: when the store answers at once, the thread that delivers the timer carries out
                // the fault itself, and stands in whatever the test holds of it.
                _delivering = OwnThread.Run(Leadership.DeliverDueTimers);
                break;
            default:
                await MasterFault.FaultAsync(_master!, id);
                break;
        }

        await FaultedAsync();
    }

    // The next write is in doubt, and the master faults with it while no clock moves: the store takes its commit, the answer is
    // lost, and another master has the store by then. Without a store its publication fails, in the call that makes it.
    public void FaultWithTheNextWrite()
    {
        if (kind == FaultKindEnum.FailedPublication)
        {
            _master!.ArmFault(EngineFaultPointEnum.BeforePublication);
            return;
        }

        Store.Confirming = _ => Task.FromResult(false);
        Store.Committed = () =>
        {
            Store.Committed = null;
            throw LostAnswer();
        };
    }

    public static LatticeException LostAnswer() => new(LatticeErrorEnum.IndeterminateOutcome, "The answer was lost.");

    // The master is Faulted. It asks its store nothing more, so the store then serves the next master.
    public async Task FaultedAsync()
    {
        await Eventually.HoldsAsync(() => _master!.State == LatticeDatabaseStateEnum.Faulted, () => $"The master did not fault: it is {_master!.State}.");
        Store.Committing = null;
        Store.Confirming = null;
    }

    public Task StoreReleasedAsync() => Eventually.HoldsAsync(() => Store.Released, "The Faulted master did not let its store go.");

    public async ValueTask DisposeAsync()
    {
        if (_master is not null)
        {
            Assert.Null(await Eventually.EndsAsync(_master.DisposeAsync().AsTask(), "the close of the master"));
        }

        // Nothing else sees a timer whose callback failed.
        Assert.Null(await Eventually.EndsAsync(_delivering));
    }

    private async Task LoseTheStoreAsync(long id)
    {
        Store.Committing = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        Store.Confirming = _ => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.");
        var arms = Leadership.ArmCount;
        var write = _master!.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, name: 8)).AsTask();
        await Operations.AdvanceOnceArmedAsync(Attempt, Attempt);
        await DurableMaster.DriveAsync(Leadership, arms, write, Step);
        var failure = await Assert.ThrowsAsync<LatticeException>(() => write);
        Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
    }
}
