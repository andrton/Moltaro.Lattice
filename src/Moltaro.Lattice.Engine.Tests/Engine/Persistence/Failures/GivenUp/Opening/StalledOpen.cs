using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.Opening;

// The open of a Durable master, with the default times, whose calls to the store do not return when a test says so. Every
// clock of the master is the one that the test moves, and its native memory is counted.
internal sealed class StalledOpen : IAsyncDisposable
{
    // What a store that is not new holds: so many in its base, and the rest in the journal behind it.
    private const int Pieces = 6;

    private readonly List<StuckCall> _calls = [];
    private readonly CancellationTokenSource _caller = new();
    private readonly int _pieces;
    private Task _ending = Task.CompletedTask;
    private Task? _closing;

    private StalledOpen(ControlledProvider provider, int pieces)
    {
        Provider = provider;
        _pieces = pieces;
        Master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceProvider = provider,
        }, new EngineTestInputs { Time = Clock, Allocator = Allocator, DisableBackgroundMaintenance = true });
    }

    public ControlledProvider Provider { get; }
    public ControlledTime Clock { get; } = new();
    public CountingNativeAllocator Allocator { get; } = new();
    public EngineDatabase Master { get; }
    public Task Opening { get; private set; } = Task.CompletedTask;

    public static StalledOpen OfANewStore() => new(new ControlledProvider(), pieces: 0);

    public static async Task<StalledOpen> OfAStoreAsync(int inBase = Pieces / 2)
    {
        var provider = new ControlledProvider();
        await using (var master = await DurableMaster.OpenAsync(provider))
        {
            for (var id = 1; id <= Pieces; id++)
            {
                await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, 4)).AsTask().WaitAsync(Bound);
                if (id == inBase)
                {
                    await master.CheckpointAsync().WaitAsync(Bound);
                }
            }
        }

        // Without the calls and the close of that master.
        return new StalledOpen(provider.Copy(), Pieces);
    }

    // The call of the step does not return, whatever its token says.
    public StuckCall Hold(OpenStepEnum step, BlockedThreadEnum blocks = BlockedThreadEnum.None)
    {
        var call = Stuck($"the call of the step {step}", blocks);
        var passing = step is OpenStepEnum.LaterRow or OpenStepEnum.LaterEntry ? 1 : 0;
        switch (step)
        {
            case OpenStepEnum.Acquire:
                Provider.Acquiring = HoldAsync;
                break;

            case OpenStepEnum.FirstRow or OpenStepEnum.LaterRow:
                Provider.ReadingRow = HoldAsync;
                break;

            case OpenStepEnum.FirstEntry or OpenStepEnum.LaterEntry:
                Provider.ReadingEntry = HoldAsync;
                break;

            default:
                Provider.Committing = HoldAsync;
                break;
        }

        return call;

        Task HoldAsync(CancellationToken cancellationToken) => passing-- > 0 ? Task.CompletedTask : call.HoldAsync(cancellationToken);
    }

    // The close of the session that the open was given does not return.
    public StuckCall HoldClose(BlockedThreadEnum blocks = BlockedThreadEnum.None)
    {
        var call = Stuck("the close of the session", blocks);
        Provider.Releasing = call.HoldAsync;
        return call;
    }

    // On a thread of its own, which a provider may block.
    public void Begin() => Opening = OwnThread.Run(() => Master.OpenAsync(_caller.Token).AsTask());

    // Likewise: nothing waits for it here, and what it brings about is seen at the open.
    public void End(OpenEndingEnum ending)
    {
        switch (ending)
        {
            case OpenEndingEnum.Deadline:
                _ending = OwnThread.Run(() => Move(StalledMaster.OpenTimeout));
                break;

            case OpenEndingEnum.Caller:
                _ending = OwnThread.Run(_caller.Cancel);
                break;

            default:
                _closing = OwnThread.Run(() => Master.CloseAsync().AsTask());
                break;
        }
    }

    public void Move(TimeSpan time)
    {
        Clock.Advance(time);
        Clock.DeliverDueTimers();
    }

    // How the open ended: after so many more attempts at the most, and without waiting for the calls that are out. Nothing of
    // the instance is left then.
    public async Task<Exception> FailureAsync(int attempts)
    {
        await StalledMaster.PassAsync(Clock, StalledMaster.Attempt, () => Opening.IsCompleted,
            passed => $"The open waits {passed} attempts after its end for {string.Join(" and ", _calls.Where(call => call.HasBegun).Select(call => call.Name))}. The clock: {Clock.Describe()}.",
            attempts);
        var failure = await Eventually.EndsAsync(Opening);
        Assert.NotNull(failure);
        if (_closing is not null)
        {
            Assert.Null(await Eventually.EndsAsync(_closing));
        }

        ExpectNothingLeft();
        return failure;
    }

    public void ExpectNothingLeft()
    {
        Assert.Equal(LatticeDatabaseStateEnum.Closed, Master.State);
        Assert.Equal(0, Master.Budget.Charged);
        Allocator.ExpectEverythingReturned();
    }

    // The provider returns from every call only now: it hands over what it was asked for, and the store is free once it is out
    // of them. Nothing of that reaches the closed instance.
    public async Task ReturnAsync()
    {
        var requests = Allocator.Requests;
        foreach (var call in _calls)
        {
            await StalledMaster.ReturnAsync(call);
        }

        await Eventually.HoldsAsync(() => Provider is { Released: true, CallsOut: 0, BaseCallsOut: 0 },
            () => $"The store is not free once the provider has returned: {Provider.CallsOut} calls and {Provider.BaseCallsOut} reads are out, and the session was closed {Provider.CloseCalls} times.");
        Assert.False(Provider.CalledBesideAnother, "A call was made beside one whose token had not fired.");
        Assert.Equal(requests, Allocator.Requests);
        ExpectNothingLeft();
    }

    // Another instance opens the store, finds everything and writes.
    public async Task ExpectNextOpensAsync()
    {
        (Provider.Acquiring, Provider.ReadingRow, Provider.ReadingEntry, Provider.Committing, Provider.Releasing) = (null, null, null, null, null);
        await using var next = await DurableMaster.OpenAsync(Provider);
        var pieces = next.Set<PieceSchema.Piece>();
        Assert.Equal(Enumerable.Range(1, _pieces).Select(id => (long)id), pieces.Enumerate().Select(piece => piece.Id).Order());
        await pieces.InsertAsync(PieceSchema.Of(_pieces + 1, 4)).AsTask().WaitAsync(Bound);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var call in _calls)
        {
            call.Return();
        }

        await Task.WhenAll(_ending, Opening).WaitAsync(Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Master.DisposeAsync().AsTask().WaitAsync(Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _caller.Dispose();
    }

    private StuckCall Stuck(string name, BlockedThreadEnum blocks)
    {
        var call = new StuckCall(name, ignoresToken: true, blocks);
        _calls.Add(call);
        return call;
    }
}
