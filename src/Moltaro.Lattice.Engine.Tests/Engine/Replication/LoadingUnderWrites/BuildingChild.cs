using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.LoadingPeer;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// A child that loads its database, for the first time or again, and is held once between LoadEnd and Ready, and its master.
// The master makes a change while it sends the database, and the child is held where it applies that change, under the lock
// of its writes as the build of its indexes is. The master's clocks of delivery and of the silence of its child, and the
// child's of its signs of life, move only when the test moves them.
internal sealed class BuildingChild : IAsyncDisposable
{
    public static readonly TimeSpan Timeout = new LatticeDatabaseOptions().SlowPeerTimeout;

    private readonly HeldEngineCallback _hold = new();
    private readonly BuildingSetup _setup;

    // The loads before the one that is held.
    private readonly int _before;

    private int _loads;
    private int _changes;
    private bool _holds;

    // A master that has closed does not say it any more.
    private Uri _masterAddress = null!;

    private BuildingChild(bool again, BuildingSetup? setup)
    {
        _before = again ? 1 : 0;
        _holds = !again;
        _setup = setup ?? new BuildingSetup();
    }

    public ControlledTime Delivery { get; } = new();

    public ControlledTime Silence { get; } = new();

    public SignsOfLife Signs { get; } = new();

    // The clock of the attempts of the child and of what it asks of its master: the time of the machine, so that it comes back
    // by itself.
    public CountedTime ChildTime { get; } = new();

    public EngineDatabase Master { get; private set; } = null!;

    public EngineDatabase Child { get; private set; } = null!;

    public ReturningLink Link { get; private set; } = null!;

    // The first open of the child.
    public Task Opening { get; private set; } = Task.CompletedTask;

    // Called by the child before each send.
    public Action<ReadOnlyMemory<byte>>? BeforeChildSend { get; set; }

    // Called by the child where it was held, once it goes on.
    public Action? GoingOn { get; set; }

    // The load that is held and those after it.
    public int Loads => Volatile.Read(ref _loads) - _before;

    public int Cursors => Read(() => Master.Parts!.Delivery.CursorCount);

    public int Claims => Read(() => Master.Parts!.Delivery.ClaimCount);

    public int Heartbeats => Link.Passes[^1].FromChild.Count(frame => frame.Kind == FrameKindEnum.Heartbeat);

    // The child is held when this returns.
    public static async Task<BuildingChild> OpenAsync(bool again, BuildingSetup? setup = null)
    {
        if (again)
        {
            var following = await FollowAsync(setup);
            await following.LoadAgainAsync();
            return following;
        }

        var nodes = new BuildingChild(again: false, setup);
        await nodes.OrDisposeAsync(async () =>
        {
            await nodes.OpenNodesAsync();
            await nodes._hold.ReachedAsync(nodes.Opening);
        });
        return nodes;
    }

    // The child has loaded for the first time and follows its master.
    public static async Task<BuildingChild> FollowAsync(BuildingSetup? setup = null)
    {
        var nodes = new BuildingChild(again: true, setup);
        await nodes.OrDisposeAsync(async () =>
        {
            await nodes.OpenNodesAsync();
            await nodes.FollowsAsync();
        });
        return nodes;
    }

    // The child that follows needs a load, and is held in it.
    public Task LoadAgainAsync() => OrDisposeAsync(async () =>
    {
        _holds = true;
        await LoseTooMuchAsync();
        await _hold.ReachedAsync();
    });

    public void Release() => _hold.Release();

    // The child becomes Ready with the load it had and on the connection of that load, over which its master still answers.
    public async Task ReadyWithOneLoadAsync()
    {
        var attempts = Link.Attempts;
        await BackWithOneLoadAsync();
        await Returning.AnsweredAsync(Child);
        Assert.Equal(attempts, Link.Attempts);
    }

    // The child becomes Ready with the load it had, follows its master and holds what that holds.
    public async Task BackWithOneLoadAsync()
    {
        Release();
        await FollowsAsync();
        Assert.True(Loads == 1, $"The child loaded the database {Loads} times: the master gave it up during the first load.");
        Pieces.ExpectSameAt(Master, Child);
    }

    // The child has opened. A failure says what its master has of it, which the link between the two hides from the address.
    public Task OpenedAsync() =>
        ListenFailure.ExplainChildAsync(BoundedWait.ForAsync(Opening, "The open of the child"), () => ListeningMasters.DescribeAsync(_masterAddress));

    public async Task FollowsAsync()
    {
        await OpenedAsync();
        await Eventually.HoldsAsync(() => Returning.FollowsAt(Child, Master.Position),
            () => $"The child does not follow its master at {Master.Position} after {Loads} loads: {Returning.Describe(Child)}.");
    }

    public Task<LatticeWriteResult> WriteAsync() => Returning.InsertAsync(Master, 1_000 + (long)Master.Position.Sequence).WaitAsync(Bound);

    // The child that is held has the whole load and said at once that it lives, and its master has read that.
    public async Task FirstSignOfLifeAsync()
    {
        await Eventually.HoldsAsync(() => Heartbeats == 1, () => $"The child that has its load gave {Heartbeats} signs of life, not one at once.");
        await MasterHasReadAsync(Master, Silence, (ulong)Link.Passes[^1].FromChild.Count);
    }

    // The master has sent the child everything it holds.
    public Task SentAsync() => Eventually.HoldsAsync(() => Returning.TransactionsOf(Link.Passes[^1]).Contains(Master.Position.Sequence),
        () => $"The master has not sent the child the change {Master.Position.Sequence}.");

    // The master has sent the last connection of its child a whole load.
    public Task SentTheLoadAsync() => Eventually.HoldsAsync(() => Loads == 1 && Link.Passes[^1].FromMaster.Any(frame => frame.Kind == FrameKindEnum.LoadEnd),
        "The master has not sent the load.");

    // An interval passes on the master and on its child, which gives a sign of life, and the wait of the master begins anew.
    public async Task PassAnIntervalAsync()
    {
        await MasterWaitsAsync(Silence);
        await Signs.CountFromTheLastSendAsync();
        var heard = Heartbeats;
        Pass(Silence, Interval);
        Pass(Signs.Time, Interval);
        await Eventually.HoldsAsync(() => Heartbeats > heard, "The child gave no sign of life at the end of its interval.");
        await MasterWaitsAsync(Silence);
    }

    // The child follows, and its master gives it up for a change it does not confirm. It needs a load, since the master has
    // made another change by the time the link lets it come back.
    public async Task LoseTooMuchAsync()
    {
        await Returning.AcknowledgedAsync(Child, Link.Passes[0], Master.Position);
        Link.Refusing = true;
        using (Child.SuspendApplying())
        {
            await WriteAsync();
            await Delivery.AdvanceOnceArmedAsync(Timeout, Timeout);
            await Eventually.HoldsAsync(() => Cursors == 0, "The master did not give up a child that follows and confirms nothing.");
            await WriteAsync();
        }

        Link.Refusing = false;
    }

    public async ValueTask DisposeAsync()
    {
        Release();
        if (Child is not null)
        {
            await Child.DisposeAsync().AsTask().WaitAsync(Bound);
            await Opening.WaitAsync(Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (Link is not null)
        {
            await Link.DisposeAsync();
        }

        if (Master is not null)
        {
            await Master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    private async Task OrDisposeAsync(Func<Task> begin)
    {
        try
        {
            await begin();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private async Task OpenNodesAsync()
    {
        Master = await DeliveryMaster.OpenAsync(_setup.Limit, silence: SilenceTimeout, store: _setup.Store, inputs: new EngineTestInputs
        {
            DeliveryTime = Delivery,
            ChildSilenceTime = Silence,
            OperationTime = _setup.OperationTime,
            BeforeMasterSend = (bytes, _) => BeforeMasterSendAsync(bytes),
        });
        if (_setup.LargeBase)
        {
            await Pieces.InsertBeyondALinkAsync(Master);
        }
        else
        {
            await Pieces.InsertAsync(Master, 1, 16, dataBytes: 16);
        }

        _masterAddress = Master.ListenUri!;
        Link = ReturningLink.Start(_masterAddress);
        Link.FromMaster = (_, frame) => ValueTask.FromResult(IsSecondChange(frame) && _setup.SecondChange is { } second ? second(frame) : frame);
        Child = EngineDatabase.Create(Returning.ChildOptions(Link.Address, submitting: _setup.Submitting), new EngineTestInputs
        {
            Allocator = _setup.ChildMemory,
            DeliveryTime = ChildTime,
            ChildSilenceTime = Signs.Time,
            ChildSocketSend = _setup.ChildSend,
            BeforeChildFollowing = _setup.BeforeFollowing,
            BeforeChildPreparationMember = _ => HoldOnce(),
            AtReloadStep = step =>
            {
                if (step == ReloadStepEnum.CaughtUp)
                {
                    _setup.AfterTheBuild?.Invoke();
                }
            },
            BeforeChildSendAdmission = bytes =>
            {
                Signs.Sending(bytes);
                BeforeChildSend?.Invoke(bytes);
            },
        });
        Opening = Task.Run(() => Child.OpenAsync(_setup.Cancellation).AsTask(), CancellationToken.None);
    }

    private void HoldOnce()
    {
        if (Loads == 1 && _holds)
        {
            _holds = false;
            _hold.Hold();
            GoingOn?.Invoke();
        }
    }

    private async ValueTask BeforeMasterSendAsync(ReadOnlyMemory<byte> bytes)
    {
        // The reply to a child that comes back brings no schema.
        if (WireFrame.TryTake(bytes.Span, out var first) && first.Kind == FrameKindEnum.HelloReply
            && WireFrame.TryTake(bytes.Span[first.Bytes.Length..], out var second) && second.Kind == FrameKindEnum.Schema
            && Interlocked.Increment(ref _loads) > _before)
        {
            Volatile.Write(ref _changes, 0);
            await WriteAsync();
            if (_setup.SecondChange is not null)
            {
                await WriteAsync();
            }
        }

        if (_setup.DuringBase is { } during && Loads == 1 && Master.Counters.ActiveCaptures == 1)
        {
            await during(this);
        }
    }

    private bool IsSecondChange(WireFrame frame) => frame.Kind == FrameKindEnum.Transaction && Loads > 0 && Interlocked.Increment(ref _changes) == 2;

    private T Read<T>(Func<T> read)
    {
        lock (Master.Parts!.Delivery.Writes)
        {
            return read();
        }
    }
}
