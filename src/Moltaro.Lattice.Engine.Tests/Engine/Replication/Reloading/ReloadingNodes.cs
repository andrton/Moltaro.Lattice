using System.Diagnostics;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A child that has loaded round 1 and is made to need a load again, whose reload a test can hold at any moment
// (ReloadMomentEnum). The clocks of its waits stand still unless the test moves them, so that a wait that ends was woken.
//
// The child loses too much when its master writes the next round while it is away, which is more than the master keeps for
// it. While the master sends the load that follows, it writes a note, so that every reload has a change to catch up with.
//
// A wait for the reload fails at once when the child does not load again (ReloadsOf.FailIfItStays).
internal sealed class ReloadingNodes : ReturningNodes
{
    // Less than a round, more than a note.
    private const long KeptForAChild = 64 * 1024;

    private const long FirstNoteOfALoad = 1_000;

    private readonly ReloadSetup _setup;

    // Guards the holds, the steps, the masters and what the link saw, which the link, the child and the test reach.
    private readonly Lock _lock = new();

    private readonly Dictionary<ReloadMomentEnum, HeldEngineCallback> _holds = [];

    private readonly List<ReloadStepEnum> _steps = [];

    private readonly List<EngineDatabase> _earlier = [];

    private volatile FrameKindEnum[] _withheld = [];

    private long _notes = FirstNoteOfALoad;

    private bool _writesDuringTheLoad;

    private HeldEngineCallback? _entities;

    private ReloadingNodes(ReloadSetup setup)
    {
        _setup = setup;
    }

    // The clock of ReloadReadTimeout.
    public ControlledTime ReadTime { get; } = new() { BeforeEachTimestamp = ReadingThread.CountLook };

    // The clock of the waits for a position.
    public ControlledTime PositionTime { get; } = new();

    // The round the master holds.
    public long Round { get; private set; } = 1;

    // The steps the child has reached, in their order.
    public IReadOnlyList<ReloadStepEnum> Steps
    {
        get
        {
            lock (_lock)
            {
                return [.. _steps];
            }
        }
    }

    public static Task<ReloadingNodes> OpenAsync(ReloadSetup? setup = null) => OpenAsync(new ReloadingNodes(setup ?? new ReloadSetup()), async nodes =>
    {
        nodes.Master = await nodes.OpenMasterAsync(round: 1);
        nodes.Link = ReturningLink.Start(nodes.Master.ListenUri!);
        nodes.Link.FromChild = nodes.FromChildAsync;
        nodes.Link.FromMaster = nodes.FromMasterAsync;
        nodes.Child = await ReplicationNodes.OpenChildAsync(nodes.ChildOptions(nodes._setup, nodes.Link.Address), nodes.ChildInputs(nodes._setup));
    });

    // Another child of the master, opened now with what the setup says. It has a change to catch up with, as a reload has.
    public Task<EngineDatabase> OpenFreshAsync(ReloadSetup setup)
    {
        Volatile.Write(ref _writesDuringTheLoad, true);
        return ReplicationNodes.OpenChildAsync(ChildOptions(setup, Master.ListenUri!), ChildInputs(setup));
    }

    // A MemoryOnly master with a history of its own that holds the round given.
    public async Task<EngineDatabase> OpenMasterAsync(long round)
    {
        EngineDatabase? master = null;
        master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = _setup.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            PendingDeliveryByteLimit = KeptForAChild,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
        }, new EngineTestInputs
        {
            // As the child (ReloadSetup.Time), so that each hears the signs of life of the other.
            Time = TimeProvider.System,
            OperationTime = _setup.MasterTime,
            BeforeMasterSend = (bytes, _) => WriteDuringTheLoadAsync(master, bytes),
        });
        await ReloadSchema.WriteRoundAsync(master, round, _setup.Data);
        return master;
    }

    // Holds the child the next time it reaches the moment, until the test releases it. One hold for a moment at a time.
    public HeldEngineCallback HoldAt(ReloadMomentEnum moment)
    {
        var held = new HeldEngineCallback();
        lock (_lock)
        {
            _holds.Add(moment, held);
        }

        return held;
    }

    // The child stands at the moment, and says so of itself where its state follows from it.
    public async Task ReachedAsync(ReloadMomentEnum moment, HeldEngineCallback held)
    {
        var reached = held.ReachedAsync();
        await UntilAsync(() => reached.IsCompleted, () => $"The child did not come to the moment {moment}: {Describe()}.");
        await reached;
        if (moment >= ReloadMomentEnum.Loading)
        {
            await StepAsync(ReloadStepEnum.Freed);
        }

        if (moment >= ReloadMomentEnum.Marked)
        {
            var state = moment >= ReloadMomentEnum.CatchingUp ? LatticeDatabaseStateEnum.CatchingUp : LatticeDatabaseStateEnum.Loading;
            await Eventually.HoldsAsync(() => Child.State == state, () => $"The child is {Child.State} at the moment {moment}, not {state}.");
        }
    }

    // From now on the frames of these kinds do not reach the child over the connection it has. The next ones pass everything.
    public void Withhold(params FrameKindEnum[] kinds) => _withheld = kinds;

    // The network fails, and the master writes the next round, of which it keeps nothing for the child. The network is back
    // then, unless the test says otherwise.
    public async Task<LatticePosition> LoseTooMuchAsync(bool back = true)
    {
        Link.Cut(refusing: true);
        await MasterServesAsync(Master, 0);

        // One change of any size is kept, so the round is written twice.
        await ReloadSchema.WriteRoundAsync(Master, ++Round, _setup.Data);
        var written = await ReloadSchema.WriteRoundAsync(Master, Round, _setup.Data);
        await Eventually.HoldsAsync(() => Master.Counters.PendingDeliveryBytes == 0, "The master keeps the round for the child it lost.");
        BeginReload();
        Link.Refusing = !back;
        return written;
    }

    // Another master takes the place of the one the child had, which stays open. The link refuses until the test says
    // otherwise, and the connection the child has is lost unless it leaves that to the test.
    public void TakeOver(EngineDatabase next, long round, bool cut = true)
    {
        lock (_lock)
        {
            _earlier.Add(Master);
        }

        Master = next;
        Round = round;
        BeginReload();
        Link.Refusing = true;
        Link.LeadTo(next.ListenUri!);
        if (cut)
        {
            Link.Cut(refusing: true);
        }
    }

    // Loses too much and is held at the moment.
    public async Task<HeldEngineCallback> ReloadUntilAsync(ReloadMomentEnum moment)
    {
        var held = HoldAt(moment);
        await LoseTooMuchAsync();
        await ReachedAsync(moment, held);
        return held;
    }

    // The same for a connection that is lost at the moment, with a part of the load still missing: on Linux a connection
    // that was reset still gives what it had brought before, and the child completes a load that had come whole.
    public async Task<HeldEngineCallback> ReloadPartlyUntilAsync(ReloadMomentEnum moment)
    {
        if (moment >= ReloadMomentEnum.Loading)
        {
            return await ReloadUntilAsync(moment);
        }

        var held = HoldAt(moment);
        await LoseTooMuchWithoutEntitiesAsync();
        await ReachedAsync(moment, held);
        return held;
    }

    // The link keeps the entities of the load that begins, until that connection is lost.
    public async Task LoseTooMuchWithoutEntitiesAsync()
    {
        _entities = HoldAt(ReloadMomentEnum.Loading);
        await LoseTooMuchAsync();
        await ReachedAsync(ReloadMomentEnum.Marked, _entities);
    }

    // The same instance is Ready again, follows its master, and holds what the master holds at one position of both. A write
    // that comes to the master meanwhile reaches the child later, so a comparison during which the master moved says nothing
    // and begins again.
    public async Task ReloadedAsync(int reloads = 1)
    {
        await UntilAsync(() => StepsAt(ReloadStepEnum.Published) >= reloads, () => $"The child has published {StepsAt(ReloadStepEnum.Published)} reloads, not {reloads}: {Describe()}.");
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var position = Master.Position;
            await FollowsAsync();
            var ofMaster = await ReloadSchema.NotesOfAsync(Master);
            var ofChild = await ReloadSchema.NotesOfAsync(Child);
            var after = Master.Position;
            if (after == position && ofMaster.SequenceEqual(ofChild))
            {
                return;
            }

            if (after == position || waited.Elapsed > Bound)
            {
                Assert.Fail($"The master was at {position} before the notes were read and at {after} after, and holds {string.Join(", ", ofMaster)}, the child {string.Join(", ", ofChild)}: {Describe()}.");
            }
        }
    }

    // The node holds the notes given, and beside them those written while a load was sent.
    public async Task ExpectNotesAsync(EngineDatabase node, params long[] own)
    {
        var ofLoads = Enumerable.Range(0, (int)(Interlocked.Read(ref _notes) - FirstNoteOfALoad)).Select(note => FirstNoteOfALoad + note);
        Assert.Equal(own.Concat(ofLoads), await ReloadSchema.NotesOfAsync(node));
    }

    // The child is Ready, follows its master and is at its position, with the entries of its round.
    public async Task FollowsAsync()
    {
        await UntilAsync(() => Says(LatticeDatabaseStateEnum.Ready, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None) && Child.GetLocalStatus().Position == Master.Position,
            () => $"The child does not follow its master at {Master.Position}: {Describe()}.");
        await new EntryReads(Child).ExpectRoundAsync(Round);
    }

    // The row of the status the child is in.
    public bool Says(LatticeDatabaseStateEnum state, LatticeConnectionStateEnum connection, LatticeStatusReasonEnum reason)
    {
        var status = Child.GetLocalStatus();
        return (status.State, status.Connection, status.Reason) == (state, connection, reason);
    }

    // The clock of ReloadReadTimeout moves on. A read that waits looks at it once the time it saw left has passed.
    public void PassReadTime(TimeSpan time) => ReadTime.Advance(time);

    // The reads begun during a reload all wait for its end.
    public Task WaitingAsync(IReadOnlyCollection<Task> reads) => ReadingThread.WaitingAsync(reads, () => ReloadsOf.FailIfItStays(Link));

    // The same for a read that a callback of the test held inside: its thread was blocked there too.
    public async Task WaitingAfterAsync(HeldEngineCallback hold, Task read)
    {
        hold.Release();
        await Eventually.HoldsAsync(() => hold.HasContinued, "The read did not leave the callback that held it.");
        await WaitingAsync([read]);
    }

    // The time of the reload is up. The clock moves no further, so a read that still waited for it would not end. The wait
    // of the test ends before that of the link that holds the reload, whose failure would hide this one.
    public static async Task ExpectRefusedAsync(IReadOnlyCollection<Task> reads)
    {
        await Task.WhenAny(Task.WhenAll(reads), Task.Delay(Bound / 2));
        Assert.True(reads.All(read => read.IsCompleted), $"{reads.Count(read => !read.IsCompleted)} of {reads.Count} reads wait for the reload, though its time is up.");
        foreach (var read in reads)
        {
            await ErrorAsync(read, LatticeErrorEnum.Unavailable);
        }
    }

    // The child waits for nothing. A wait that has just ended may still be about to give its timer back.
    public Task NoTimersAsync() => Eventually.HoldsAsync(() => (ReadTime.LiveTimers, PositionTime.LiveTimers, _setup.Time.LiveTimers) == (0, 0, 0),
        () => $"The child has {ReadTime.LiveTimers} timers of a reload, {PositionTime.LiveTimers} of waits for a position and {_setup.Time.LiveTimers} others.");

    // Time for a reload that does not wait where it has to: another child loads the whole database.
    public async Task OtherWorkAsync()
    {
        await using var other = await ReplicationNodes.OpenChildAsync(Master.ListenUri!);
    }

    // The child has reached the step so many times.
    public Task StepAsync(ReloadStepEnum step, int times = 1) =>
        UntilAsync(() => StepsAt(step) >= times, () => $"The child has reached the step {step} {StepsAt(step)} times, not {times}: {Describe()}.");

    public int StepsAt(ReloadStepEnum step) => Steps.Count(reached => reached == step);

    // The condition holds, or the child showed that it does not load again.
    public Task UntilAsync(Func<bool> condition, Func<string> failure) => Eventually.HoldsAsync(() =>
    {
        ReloadsOf.FailIfItStays(Link);
        return condition();
    }, failure);

    // Every Hello the child has sent, one for each connection that reached a master.
    public HelloBody[] Hellos() => [.. Link.Passes.Where(pass => pass.FromChild.Count > 0).Select(ReloadsOf.HelloOf)];

    public string Describe()
    {
        var status = Child.GetLocalStatus();
        return $"{status.State}, {status.Connection}, {status.Reason}, at {status.Position?.ToString() ?? "no position"}, after the steps {string.Join(' ', Steps)}";
    }

    public override async ValueTask DisposeAsync()
    {
        HeldEngineCallback[] holds;
        lock (_lock)
        {
            holds = [.. _holds.Values];
            _holds.Clear();
        }

        foreach (var held in holds)
        {
            held.Release();
        }

        _entities?.Release();

        // A close waits for the reads inside, and one in the memory of a load that has ended may never leave.
        await base.DisposeAsync().AsTask().WaitAsync(Bound);
        foreach (var master in _earlier)
        {
            await master.DisposeAsync();
        }
    }

    private void BeginReload()
    {
        _withheld = [];
        Volatile.Write(ref _writesDuringTheLoad, true);
    }

    private LatticeDatabaseOptions ChildOptions(ReloadSetup setup, Uri master) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = master,
        OpenTimeout = Bound,
        SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
        SynchronizationTimeout = ReplicationNodes.BeyondTheBound,
        ShortestReconnectPause = TimeSpan.FromMilliseconds(10),
        LongestReconnectPause = TimeSpan.FromMilliseconds(50),
        ReloadReadTimeout = setup.ReloadReadTimeout ?? new LatticeDatabaseOptions().ReloadReadTimeout,
        ReadTimeLimit = setup.ReadTimeLimit,
        OperationSubmitting = setup.OperationSubmitting,
    };

    private EngineTestInputs ChildInputs(ReloadSetup setup) => new()
    {
        Time = setup.Time,
        ReloadReadTime = ReadTime,
        PositionWaitTime = PositionTime,
        AtReloadStep = AtStep,
        ReadTimestamps = setup.ReadTimestamps,
        IndexSeed = setup.IndexSeed,
        Allocator = setup.Allocator,
        Arena = setup.Arena,
        RootPageLimit = setup.RootPageLimit,
        BeforeMaintenanceWrites = setup.BeforeMaintenanceWrites,
        BeforeChildWriteAdmission = setup.BeforeWriteAdmission,
    };

    private void AtStep(ReloadStepEnum step)
    {
        lock (_lock)
        {
            _steps.Add(step);
        }

        if (step == ReloadStepEnum.Refused)
        {
            _setup.Refused?.Invoke();
            return;
        }

        var moment = step switch
        {
            ReloadStepEnum.Marked => ReloadMomentEnum.Marked,
            ReloadStepEnum.Swept => ReloadMomentEnum.Swept,
            ReloadStepEnum.Freed => ReloadMomentEnum.Freed,
            ReloadStepEnum.CaughtUp => ReloadMomentEnum.CaughtUp,
            ReloadStepEnum.Published => ReloadMomentEnum.Published,
            _ => default,
        };
        TakeHold(moment)?.Hold();
    }

    private async ValueTask<WireFrame?> FromChildAsync(LinkPass pass, WireFrame frame)
    {
        if (frame.Kind == FrameKindEnum.Hello && pass.Number > 1 && !ReloadsOf.HelloOf(pass).HoldsDatabase)
        {
            await HoldAsync(ReloadMomentEnum.Asking);
        }

        return frame;
    }

    private async ValueTask<WireFrame?> FromMasterAsync(LinkPass pass, WireFrame frame)
    {
        if (_withheld.Contains(frame.Kind))
        {
            return Heartbeat(frame);
        }

        if (pass.Number == 1 || ReloadsOf.HelloOf(pass).HoldsDatabase)
        {
            return frame;
        }

        switch (frame.Kind)
        {
            case FrameKindEnum.HelloReply:
                await HoldAsync(ReloadMomentEnum.Answered);
                break;
            case FrameKindEnum.Schema:
                await HoldAsync(ReloadMomentEnum.Accepted);
                break;
            case FrameKindEnum.Blocks:
                await HoldAsync(ReloadMomentEnum.Loading);
                break;
            case FrameKindEnum.Transaction:
                await HoldAsync(ReloadMomentEnum.CatchingUp);
                break;
        }

        return frame;
    }

    private Task HoldAsync(ReloadMomentEnum moment) => TakeHold(moment)?.HoldAsync() ?? Task.CompletedTask;

    private HeldEngineCallback? TakeHold(ReloadMomentEnum moment)
    {
        lock (_lock)
        {
            return _holds.Remove(moment, out var held) ? held : null;
        }
    }

    // Before the first bytes of a load leave the master, whose capture has begun by then: the change is not in the load for
    // certain, and the child has to apply it before it is Ready.
    private async ValueTask WriteDuringTheLoadAsync(EngineDatabase? master, ReadOnlyMemory<byte> bytes)
    {
        if (master is null || !Volatile.Read(ref _writesDuringTheLoad) || !BeginsALoad(bytes.Span))
        {
            return;
        }

        if (_setup.DuringEachReload is { } write)
        {
            await write(master);
        }
        else if (Interlocked.Exchange(ref _writesDuringTheLoad, false))
        {
            await ReloadSchema.WriteNoteAsync(master, Interlocked.Increment(ref _notes) - 1);
        }
    }

    // A resume is answered by a LoadEnd at once.
    private static bool BeginsALoad(ReadOnlySpan<byte> bytes) =>
        WireFrame.TryTake(bytes, out var first) && first.Kind == FrameKindEnum.HelloReply
        && WireFrame.TryTake(bytes[first.Bytes.Length..], out var second) && second.Kind == FrameKindEnum.Schema;
}
