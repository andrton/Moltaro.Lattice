using System.Diagnostics;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// A child that needs a load again, whose loads the test ends one after the other, each by the cause and with the master it
// names. Between two failures the link holds the question of the child for its next load, so that nothing moves, and the
// status, the reads and the waits are held against a model of what has happened.
//
// The reads either all wait, over every failure, for the load that comes at last, or are refused, because the time of the
// reload is up from its beginning.
internal sealed class FailuresInTurn : IAsyncDisposable
{
    // The connection is lost once the frame of that moment has come to the link, before it reaches the child or its master.
    private const string Lost = "lost at ";

    private const long RoundOfTheOther = 7;

    private const long OwnNote = 500_000;

    private readonly FailingLoads _loads;

    private readonly EngineDatabase _other;

    private readonly Dictionary<string, EngineDatabase> _strangers;

    private readonly EngineDatabase _first;

    private readonly EntryReads _reads;

    private readonly bool _isPatient;

    private readonly List<string> _happened = [];

    private readonly Dictionary<string, Task<long[]>> _waiting = [];

    private readonly LatticePosition _missed;

    private readonly Task _untilMissed;

    private readonly LatticeOperationId _own;

    // The attempt that stands.
    private HeldEngineCallback _asking;

    private bool _asksTheOther;

    // The model.
    private bool _hasOldData = true;

    private bool _hasSeenTheOther;

    private int _refusals;

    private bool _isTimeUp;

    private LatticeStatusReasonEnum _reason = LatticeStatusReasonEnum.ReloadRequired;

    private FailuresInTurn(FailingLoads loads, EngineDatabase other, Dictionary<string, EngineDatabase> strangers, bool isPatient, HeldEngineCallback asking,
        LatticePosition missed, Task untilMissed, LatticeOperationId own)
    {
        _loads = loads;
        _first = loads.Nodes.Master;
        _other = other;
        _strangers = strangers;
        _isPatient = isPatient;
        _asking = asking;
        _missed = missed;
        _untilMissed = untilMissed;
        _own = own;
        _reads = new EntryReads(Child);
    }

    public static IReadOnlyList<string> Kinds { get; } =
    [
        LostAt(ReloadMomentEnum.Asking), LostAt(ReloadMomentEnum.Answered), LostAt(ReloadMomentEnum.Accepted), LostAt(ReloadMomentEnum.Loading),
        LostAt(ReloadMomentEnum.CatchingUp), "closed", "memory", "name", "schema", "nobody", nameof(LoadFailureEnum.DamagedFrame), nameof(LoadFailureEnum.MisplacedFrame),
        nameof(LoadFailureEnum.ShortSchema), nameof(LoadFailureEnum.ShortChange), nameof(LoadFailureEnum.EndBeforeWhatWasShown), nameof(LoadFailureEnum.DefectOfTheChild),
    ];

    public static string LostAt(ReloadMomentEnum moment) => Lost + moment;

    // Its memory has refused two of its loads.
    public bool IsFaulted => _refusals == 2;

    private ReloadingNodes Nodes => _loads.Nodes;

    private EngineDatabase Child => Nodes.Child;

    public static async Task<FailuresInTurn> OpenAsync(bool isPatient)
    {
        var loads = await FailingLoads.OpenAsync();
        try
        {
            var other = await loads.Nodes.OpenMasterAsync(RoundOfTheOther);
            var strangers = new Dictionary<string, EngineDatabase>
            {
                ["name"] = await Returning.OpenStrangerAsync("name", PieceSchema.Schema),
                ["schema"] = await Returning.OpenStrangerAsync("schema", PieceSchema.Schema),
            };
            var own = await ReloadSchema.WriteNoteAsync(loads.Nodes.Child, OwnNote).WaitAsync(Bound);
            var asking = loads.Nodes.HoldAt(ReloadMomentEnum.Asking);
            var missed = await loads.Nodes.LoseTooMuchAsync();
            var untilMissed = loads.Nodes.Child.WaitForPositionAsync(missed, ReplicationNodes.BeyondTheBound).AsTask();
            await loads.Nodes.ReachedAsync(ReloadMomentEnum.Asking, asking);
            var world = new FailuresInTurn(loads, other, strangers, isPatient, asking, missed, untilMissed, own.OperationId);
            await world.ExpectAsync();
            return world;
        }
        catch
        {
            await loads.DisposeAsync();
            throw;
        }
    }

    public string Describe() => $"{(_isPatient ? "the reads wait" : "the reads are refused")}; {string.Join(", ", _happened)}; {Nodes.Describe()}";

    // The next load ends by the cause. The child then stands before the one after it, unless its memory has refused two.
    public async Task FailAsync(string kind, bool byOther)
    {
        if (kind == nameof(LoadFailureEnum.EndBeforeWhatWasShown))
        {
            // The positions of two histories compare with nothing.
            byOther = false;
        }

        await AskAsync(byOther);
        _happened.Add(kind + (byOther ? " (other)" : ""));

        switch (kind)
        {
            case var _ when kind.StartsWith(Lost, StringComparison.Ordinal):
                await LoseAsync(Enum.Parse<ReloadMomentEnum>(kind[Lost.Length..]));
                break;
            case "closed":
                _loads.Close();
                await EndLoadAsync(LatticeStatusReasonEnum.MasterClosed);
                break;
            case "memory":
                _loads.Fail(() => new OutOfMemoryException("The system refuses the memory of the child."));
                if (_refusals == 1)
                {
                    await FaultAsync();
                    return;
                }

                await EndLoadAsync(LatticeStatusReasonEnum.Memory);
                _refusals++;
                break;
            case "name":
                await RefuseAsync(kind, LatticeStatusReasonEnum.MasterRefused);
                break;
            case "schema":
                await RefuseAsync(kind, LatticeStatusReasonEnum.SchemaChanged);
                break;
            case "nobody":
                await AwayAsync(attempts: 3);
                break;
            default:
                _loads.Fail(Enum.Parse<LoadFailureEnum>(kind));
                await EndLoadAsync(LatticeStatusReasonEnum.ReloadFailed);
                break;
        }

        await ExpectAsync();
    }

    // Nothing fails any more, and the child has the database of the master.
    public async Task EndAsync(bool byOther)
    {
        if (IsFaulted)
        {
            await ExpectFaultedAsync();
            return;
        }

        await AskAsync(byOther);
        _happened.Add("good" + (byOther ? " (other)" : ""));
        if (byOther)
        {
            Nodes.TakeOver(_other, RoundOfTheOther, cut: false);
            Nodes.Link.Refusing = false;
        }

        _loads.Mend();
        BeginLoad();
        _asking.Release();
        await Nodes.ReloadedAsync();
        foreach (var (kind, read) in _waiting)
        {
            EntryReads.ExpectRound(kind, Nodes.Round, await read.WaitAsync(Bound));
        }

        await ExpectMissedAsync(isThere: true);
        if (byOther)
        {
            await ErrorAsync(Child.WaitForPositionAsync(_missed, Bound).AsTask(), LatticeErrorEnum.HistoryMismatch);
            await ErrorAsync(Child.GetOperationStatusAsync(_own).AsTask(), LatticeErrorEnum.HistoryMismatch);
        }
        else
        {
            await Child.WaitForPositionAsync(_missed, Bound).AsTask().WaitAsync(Bound);
            Assert.Equal(LatticeOperationStateEnum.Committed, (await Child.GetOperationStatusAsync(_own).AsTask().WaitAsync(Bound)).State);
        }

        await Eventually.HoldsAsync(() => (Nodes.ReadTime.LiveTimers, Nodes.PositionTime.LiveTimers) == (0, 0), () => $"The child still waits: {Describe()}.");
    }

    // The child closes where it stands.
    public async Task CloseAsync()
    {
        _happened.Add("closed by its application");
        await Child.CloseAsync().AsTask().WaitAsync(Bound);
        foreach (var read in _waiting.Values)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => read.WaitAsync(Bound));
        }

        await ErrorAsync(_untilMissed, _hasSeenTheOther ? LatticeErrorEnum.HistoryMismatch : LatticeErrorEnum.Unavailable);
        await Nodes.NoTimersAsync();
        Assert.Equal((LatticeDatabaseStateEnum.Closed, 0), (Child.State, Child.Budget.Charged));
    }

    public async ValueTask DisposeAsync()
    {
        _asking.Release();
        await _loads.DisposeAsync();
        await _other.DisposeAsync();
        foreach (var stranger in _strangers.Values)
        {
            await stranger.DisposeAsync();
        }
    }

    // The connection that stands leads to the master, for which the child has to lose the one it has to another.
    private async Task AskAsync(bool other)
    {
        if (_asksTheOther == other)
        {
            return;
        }

        _asksTheOther = other;
        Nodes.Link.LeadTo((other ? _other : _first).ListenUri!);
        _happened.Add("lost for another");
        await LoseAsync(ReloadMomentEnum.Asking);
        await ExpectAsync();
    }

    private async Task LoseAsync(ReloadMomentEnum moment)
    {
        if (moment == ReloadMomentEnum.Asking)
        {
            await NextAsync(Nodes.Link.Passes[^1].Cut);
            LoseBeforeALoad();
            return;
        }

        using var held = Nodes.HoldAt(moment);
        await NextAsync(() => { }, async () =>
        {
            await Nodes.ReachedAsync(moment, held);
            Nodes.Link.Passes[^1].Cut();
            held.Release();
        });

        if (moment >= ReloadMomentEnum.Loading)
        {
            BeginLoad();
            Explain(LatticeStatusReasonEnum.ConnectionLost);
            return;
        }

        // Its master has answered, so whoever refused the child before does not any more.
        if (moment == ReloadMomentEnum.Accepted && _reason is LatticeStatusReasonEnum.MasterRefused or LatticeStatusReasonEnum.SchemaChanged && !_hasOldData)
        {
            _reason = LatticeStatusReasonEnum.None;
        }

        LoseBeforeALoad();
    }

    // The load that stands before its beginning goes on, and ends for the reason.
    private async Task EndLoadAsync(LatticeStatusReasonEnum reason)
    {
        await NextAsync(() => { });
        _loads.Mend();
        BeginLoad();
        Explain(reason);
    }

    // The attempt that stands goes on, and the child stands before the next one.
    private async Task NextAsync(Action before, Func<Task>? meanwhile = null)
    {
        var next = Nodes.HoldAt(ReloadMomentEnum.Asking);
        before();
        _asking.Release();
        if (meanwhile is not null)
        {
            await meanwhile();
        }

        await Nodes.ReachedAsync(ReloadMomentEnum.Asking, next);
        _asking = next;
    }

    // Another master answers a few attempts, and then the one before is back.
    private async Task RefuseAsync(string difference, LatticeStatusReasonEnum reason)
    {
        Nodes.Link.LeadTo(_strangers[difference].ListenUri!);
        Nodes.Link.Passes[^1].Cut();
        _asking.Release();
        _reason = reason;
        await ExpectStatusAsync();
        await Nodes.Link.AttemptAsync(Nodes.Link.Attempts + 2);
        await ExpectAsync(canWrite: false);
        Nodes.Link.Refusing = true;
        Nodes.Link.LeadTo((_asksTheOther ? _other : _first).ListenUri!);
        await BackAsync(attempts: 1);
        if (_hasOldData)
        {
            // It asked to go on with what it has, and was told once more that it needs a load.
            _reason = LatticeStatusReasonEnum.ReloadRequired;
        }
    }

    private async Task AwayAsync(int attempts)
    {
        Nodes.Link.Refusing = true;
        Nodes.Link.Passes[^1].Cut();
        _asking.Release();
        await BackAsync(attempts);
        LoseBeforeALoad();
    }

    // After an attempt that reached nobody, no attempt of before is under way.
    private async Task BackAsync(int attempts)
    {
        await Nodes.Link.AttemptAsync(Nodes.Link.Attempts + attempts);
        var next = Nodes.HoldAt(ReloadMomentEnum.Asking);
        Nodes.Link.Refusing = false;
        await Nodes.ReachedAsync(ReloadMomentEnum.Asking, next);
        _asking = next;
    }

    private async Task FaultAsync()
    {
        _refusals++;
        BeginLoad();
        _asking.Release();
        await Nodes.UntilAsync(() => Nodes.Says(LatticeDatabaseStateEnum.Faulted, LatticeConnectionStateEnum.Disconnected, LatticeStatusReasonEnum.Memory),
            () => $"The child is not Faulted for its memory: {Describe()}.");
        _loads.Mend();
    }

    // The model: the first frame of a load came.
    private void BeginLoad()
    {
        _hasOldData = false;
        _hasSeenTheOther |= _asksTheOther;
        if (_reason != LatticeStatusReasonEnum.ReloadFailed)
        {
            _reason = LatticeStatusReasonEnum.None;
        }
    }

    // The model: an attempt was lost before a load. A child that serves its old data keeps the reason why it needs one.
    private void LoseBeforeALoad()
    {
        if (!_hasOldData)
        {
            Explain(LatticeStatusReasonEnum.ConnectionLost);
        }
    }

    // The model: why the child is not back. How a connection ended explains less than an answer or a failed load.
    private void Explain(LatticeStatusReasonEnum reason)
    {
        if (reason is LatticeStatusReasonEnum.ReloadFailed or LatticeStatusReasonEnum.Memory
            || _reason is not (LatticeStatusReasonEnum.ReloadFailed or LatticeStatusReasonEnum.MasterRefused or LatticeStatusReasonEnum.SchemaChanged))
        {
            _reason = reason;
        }
    }

    // The child is as the model says, in its status, its reads, its writes and its waits.
    private async Task ExpectAsync(bool canWrite = true)
    {
        await ExpectStatusAsync();
        if (canWrite)
        {
            await ErrorAsync(ReloadSchema.WriteNoteAsync(Child, 1), LatticeErrorEnum.Unavailable);
        }

        await ExpectMissedAsync(isThere: false);
        if (_hasOldData)
        {
            await _reads.ExpectRoundAsync(1);
            return;
        }

        Assert.Equal(LatticeOperationStateEnum.Unknown, (await Child.GetOperationStatusAsync(_own).AsTask().WaitAsync(Bound)).State);
        if (_isPatient)
        {
            await ExpectReadsWaitAsync();
        }
        else
        {
            await ExpectReadsRefusedAsync();
        }
    }

    // Every read waits, those of the failures before among them.
    private async Task ExpectReadsWaitAsync()
    {
        if (_waiting.Count == 0)
        {
            foreach (var kind in EntryReads.Kinds)
            {
                _waiting.Add(kind, _reads.Begin(kind));
            }
        }

        await Nodes.WaitingAsync(_waiting.Values);
    }

    // A read is refused, with what ended the last load where the reason says that one failed. The time of the reload passed
    // once, and no load after that begins it anew.
    private async Task ExpectReadsRefusedAsync()
    {
        if (!_isTimeUp)
        {
            _isTimeUp = true;
            Nodes.PassReadTime(new LatticeDatabaseOptions().ReloadReadTimeout);
        }

        var reading = _reads.Begin("get by class");
        await ReloadingNodes.ExpectRefusedAsync([reading]);
        var cause = reading.Exception!.InnerException!.InnerException;
        Assert.True(cause is not null == (_reason == LatticeStatusReasonEnum.ReloadFailed), $"A read is refused because of the failure ({cause?.Message}) while the reason is {_reason}: {Describe()}.");
    }

    // Its time is shorter than that of the holds, whose failure would hide this one.
    private Task ExpectStatusAsync() => _hasOldData
        ? ExpectStatusAsync(LatticeDatabaseStateEnum.Ready, LatticeConnectionStateEnum.Disconnected)
        : ExpectStatusAsync(LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting);

    private async Task ExpectStatusAsync(LatticeDatabaseStateEnum state, LatticeConnectionStateEnum connection)
    {
        for (var waited = Stopwatch.StartNew(); !Nodes.Says(state, connection, _reason); await Task.Delay(1))
        {
            Assert.True(waited.Elapsed < Bound / 4, $"The child is not {state}, {connection}, {_reason}: {Describe()}.");
        }
    }

    // The wait for the change the child missed goes on until a load has another history or the child is there.
    private async Task ExpectMissedAsync(bool isThere)
    {
        if (_hasSeenTheOther)
        {
            await ErrorAsync(_untilMissed, LatticeErrorEnum.HistoryMismatch);
        }
        else if (isThere)
        {
            await _untilMissed.WaitAsync(Bound);
        }
        else
        {
            Assert.False(_untilMissed.IsCompleted, $"A wait for a change the child does not have ended {_untilMissed.Status}: {Describe()}.");
        }
    }

    // It stops for good.
    private async Task ExpectFaultedAsync()
    {
        var attempts = Nodes.Link.Attempts;
        foreach (var kind in EntryReads.Kinds)
        {
            await ErrorAsync(_reads.Begin(kind), LatticeErrorEnum.Unavailable);
        }

        foreach (var read in _waiting.Values)
        {
            await ErrorAsync(read, LatticeErrorEnum.Unavailable);
        }

        await ErrorAsync(_untilMissed, _hasSeenTheOther ? LatticeErrorEnum.HistoryMismatch : LatticeErrorEnum.Unavailable);
        await Nodes.NoTimersAsync();
        Assert.Equal(attempts, Nodes.Link.Attempts);
        Assert.Equal(0, Nodes.StepsAt(ReloadStepEnum.Published));
        await Child.CloseAsync().AsTask().WaitAsync(Bound);
    }
}
