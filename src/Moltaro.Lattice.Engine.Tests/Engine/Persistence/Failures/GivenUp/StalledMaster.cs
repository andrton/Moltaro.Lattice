using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A Durable master with the default times whose calls to the store do not return when a test says so. Every clock of the
// master is the one that the test moves, so what the test has moved it by is what an application would have waited.
internal sealed class StalledMaster : IAsyncDisposable
{
    public static readonly TimeSpan OpenTimeout = new LatticeDatabaseOptions().OpenTimeout;
    public static readonly TimeSpan Attempt = new LatticeDatabaseOptions().PersistenceAttemptTimeout;
    public static readonly TimeSpan Recovery = new LatticeDatabaseOptions().PersistenceRecoveryTimeout;
    public static readonly TimeSpan Interval = new LatticeDatabaseOptions().LeadershipCheckInterval;
    public static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    // Covers every pause between two questions of the master.
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    // The longest pause after a failed checkpoint, shorter than an attempt (LatticeDatabaseOptions.CheckpointAge).
    public static readonly TimeSpan Age = TimeSpan.FromSeconds(3);

    private readonly List<StuckCall> _calls = [];
    private readonly List<HeldEngineCallback> _notBegun = [];
    private Action? _beforeNextCall;
    private EngineDatabase? _master;
    private bool _closeHeld;
    private int _asked;

    private StalledMaster(ControlledProvider provider) => Provider = provider;

    public ControlledProvider Provider { get; }
    public ControlledTime Clock { get; } = new();
    public EngineDatabase Master => _master!;
    public ILatticeSet<PieceSchema.Piece> Pieces => Master.Set<PieceSchema.Piece>();

    // The IDs of the writes that took a new one, in their order.
    public List<LatticeOperationId> Ids { get; } = [];

    // How often the master has asked a store that a test took away whether it leads.
    public int Asked => Volatile.Read(ref _asked);

    // Without the check of its leadership, unless the test is about it, and then at the default interval or the one given.
    // Without checkpoints, unless the test says from how many bytes of journal on one starts by itself. With children only at
    // the address given.
    public static async Task<StalledMaster> OpenAsync(bool checks = false, ControlledProvider? provider = null, Action? beforeStoreCall = null,
        TimeSpan? interval = null, long? checkpointBytes = null, Uri? listenUri = null)
    {
        var stalled = new StalledMaster(provider ?? new ControlledProvider());
        stalled._master = await DurableMaster.OpenAsync(stalled.Provider, stalled.Clock, stalled.Ids.Add, attempt: Attempt,
            leadership: stalled.Clock, recovery: Recovery, interval: checks ? interval ?? Interval : TimeSpan.FromDays(1), beforeStoreCall: BeforeCall,
            checkpoints: checkpointBytes is { } bytes ? (bytes, Age) : null, listenUri: listenUri);
        await stalled.WaitsAsync();
        return stalled;

        void BeforeCall()
        {
            beforeStoreCall?.Invoke();
            Interlocked.Exchange(ref stalled._beforeNextCall, null)?.Invoke();
        }
    }

    // Until nothing uses the store and the master waits for its next check, rotation and retirement. The timers of a window, an
    // attempt and a wait for the turn count on the clock as well, so the use of the store is read before and after it.
    public Task WaitsAsync() =>
        Eventually.HoldsAsync(() => NothingUnderWay() && Clock.ArmedTimers >= 3 && NothingUnderWay(),
            () => $"The master did not come to rest: {string.Join("; ", Master.UnderWay().UnderWay)}. {Describe()}");

    public Task<LatticeWriteResult> Insert(long id, int name = 4, int? data = null) => Pieces.InsertAsync(PieceSchema.Of(id, name, data: data)).AsTask();

    public void Move(TimeSpan time)
    {
        Clock.Advance(time);
        Clock.DeliverDueTimers();
    }

    public StuckCall Stuck(string name, bool ignoresToken = true, BlockedThreadEnum blocks = BlockedThreadEnum.None)
    {
        var call = new StuckCall(name, ignoresToken, blocks);
        _calls.Add(call);
        return call;
    }

    // The next commit of a group stands in the store and its answer is lost, as when the connection ends: the master takes
    // its store back and looks for the receipt.
    public void LoseNextAnswer() => Provider.Committed = () =>
    {
        Provider.Committed = null;
        throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The answer was lost.");
    };

    // The next commit of writes does not return. Arrived: the store has it, and only the answer is missing. The commits that
    // the master makes for itself go through, and so does each later one.
    public StuckCall HoldNextCommit(bool arrived, BlockedThreadEnum blocks = BlockedThreadEnum.None, bool ignoresToken = true)
    {
        var call = Stuck(arrived ? "a commit whose answer does not come" : "a commit that does not arrive", ignoresToken, blocks);
        if (arrived)
        {
            Provider.Answering = HoldAsync;
        }
        else
        {
            Provider.Committing = HoldAsync;
        }

        return call;

        Task HoldAsync(CancellationToken cancellationToken)
        {
            if (Provider.Lent.Decisions.IsEmpty)
            {
                return Task.CompletedTask;
            }

            (Provider.Committing, Provider.Answering) = (null, null);
            return call.HoldAsync(cancellationToken);
        }
    }

    // The next question of the master, whether it still leads, does not return. Once it does, its answer is the one given. The
    // questions behind it find the store as it was set before.
    public StuckCall HoldNextQuestion(string name = "the question whether the master leads", bool ignoresToken = true, bool leads = true,
        BlockedThreadEnum blocks = BlockedThreadEnum.None)
    {
        var call = Stuck(name, ignoresToken, blocks);
        var behind = Provider.Confirming;
        Provider.Confirming = async cancellationToken =>
        {
            Provider.Confirming = behind;
            await call.HoldAsync(cancellationToken);
            return leads;
        };
        return call;
    }

    // The next question gets an answer, that the master leads or that the store does not confirm. The questions behind it find
    // the store as it was set before. The task completes with the answer.
    public Task AnswerNextQuestion(bool leads)
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var behind = Provider.Confirming;
        Provider.Confirming = _ =>
        {
            Provider.Confirming = behind;
            answered.SetResult();
            return leads ? Task.FromResult(true) : throw Failed(answers: true);
        };
        return answered.Task;
    }

    // The next lookup does not return. Once it does, it answers with what the store holds.
    public StuckCall HoldNextLookup(string name, bool ignoresToken = true)
    {
        var call = Stuck(name, ignoresToken);
        Provider.LookingUp = cancellationToken =>
        {
            Provider.LookingUp = null;
            return call.HoldAsync(cancellationToken);
        };
        return call;
    }

    // The next call for the base of the kind given does not return. Each later one goes through.
    public StuckCall HoldNextBaseCall(BaseCallKindEnum kind, bool ignoresToken = true, BlockedThreadEnum blocks = BlockedThreadEnum.None)
    {
        var call = Stuck($"a call for the base, {kind}", ignoresToken, blocks);
        switch (kind)
        {
            case BaseCallKindEnum.Save:
                Provider.Saving = (_, cancellationToken) => HoldAsync(cancellationToken);
                break;

            case BaseCallKindEnum.ArrivedSave:
                Provider.AnsweringSave = HoldAsync;
                break;

            case BaseCallKindEnum.Move:
                Provider.Moving = HoldAsync;
                break;

            default:
                Provider.AnsweringMove = HoldAsync;
                break;
        }

        return call;

        Task HoldAsync(CancellationToken cancellationToken)
        {
            (Provider.Saving, Provider.AnsweringSave, Provider.Moving, Provider.AnsweringMove) = (null, null, null, null);
            return call.HoldAsync(cancellationToken);
        }
    }

    // The close of the session does not return. That of the master fails then, and the cleanup of the test lets it.
    public StuckCall HoldClose(BlockedThreadEnum blocks = BlockedThreadEnum.None)
    {
        var call = Stuck("the close of the session", blocks: blocks);
        _closeHeld = true;
        Provider.Releasing = call.HoldAsync;
        return call;
    }

    // The next call has no thread until the test gives it one. If its attempt ends before, it is never made: the provider never
    // sees it, and the connection of the session stays as it is. Closing this lets it go on.
    public HeldEngineCallback HoldNextCallBeforeItBegins()
    {
        var held = new HeldEngineCallback();
        _notBegun.Add(held);
        Volatile.Write(ref _beforeNextCall, held.Hold);
        return held;
    }

    // The write waits for its commit, which does not return and has just been given up.
    public async Task GiveUpAsync(StuckCall commit)
    {
        await commit.BegunAsync();
        Move(Attempt);
    }

    // The provider returns from the call now, and the engine has heard it once this returns, as in RefuseAsync.
    public static Task ReturnAsync(StuckCall call) => OwnThread.Run(call.Return);

    // The provider says now that the store rolled the commit back. The engine has heard it once this returns: on a thread with
    // nothing around it, all that follows from the end of the call runs inside Refuse.
    public static Task RefuseAsync(StuckCall commit) => OwnThread.Run(() => Refuse(commit));

    public static void Refuse(StuckCall commit) =>
        commit.Fail(new LatticeException(LatticeErrorEnum.Unavailable, "The store rolled the commit back."));

    // The commit of a write is out: it is given up, and what follows from that takes place.
    public async Task BringAboutAsync(AfterwardsEnum afterwards)
    {
        switch (afterwards)
        {
            case AfterwardsEnum.Faulted:
                TakeStoreAway();
                Move(Attempt);
                await AskedAsync(0, "once the commit was given up");
                Move(Recovery);
                await FaultsAsync("at the end of its window");
                break;

            case AfterwardsEnum.Closed:
                var closing = Master.CloseAsync().AsTask();
                Move(Attempt);
                await closing.WaitAsync(Bound);
                break;

            default:
                Move(Attempt);
                break;
        }
    }

    // The store says now that it does not confirm, also to a question whose attempt has ended.
    public static void Doubt(StuckCall question) => question.Fail(Failed(answers: true));

    // From now on a question of the master, whether it still leads, fails at once. An answer says that the store is there
    // and does not confirm, as while its standby is away.
    public void TakeStoreAway(bool answers = false) => Provider.Confirming = _ =>
    {
        Interlocked.Increment(ref _asked);
        throw Failed(answers);
    };

    // As above, and a question gets no answer until its token fires.
    public void SilenceStore() => Provider.Confirming = async cancellationToken =>
    {
        Interlocked.Increment(ref _asked);
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        throw Failed(answers: false);
    };

    public void ReturnStore() => Provider.Confirming = null;

    // Until the master has asked beyond the count given, or has ended.
    public Task AskedAsync(int count, string when) =>
        Eventually.HoldsAsync(() => Asked > count || Master.State != LatticeDatabaseStateEnum.Ready,
            () => $"The master did not ask its store {when}. {Describe()}");

    // Until the master pauses before its next question, so that the clock can go on. The pause itself is looked for, and not
    // that something was armed since the last failure: the pause may be over by then and the next question on its way to its
    // thread, and a clock that goes on by an attempt gives it up. No other wait of the master is as short as a pause.
    public Task PausesAsync() =>
        Eventually.HoldsAsync(() => Clock.HasWaitUpTo(Step), () => $"The master did not pause before its next question. {Describe()}");

    // Moves the clock and shows that the window is still open then: inside it, and only there, the master asks again.
    public async Task MoveInsideWindowAsync(TimeSpan time)
    {
        await PausesAsync();
        var asked = Asked;
        Move(time);
        await AskedAsync(asked, $"after {time} more of its window");
        Assert.True(Master.State == LatticeDatabaseStateEnum.Ready, $"The window ended too early. {Describe()}");
    }

    // Moves the clock a step at a time, each once the master has armed a timer since the last, until the condition holds;
    // returns the time moved. arms: the count of the clock before what makes the master go on.
    public async Task<TimeSpan> DriveAsync(int arms, Func<bool> until, string failure, TimeSpan? step = null)
    {
        var holds = Eventually.HoldsAsync(until, () => $"{failure} {Describe()}");
        var moved = await DurableMaster.DriveAsync(Clock, arms, holds, step ?? Step);
        await holds;
        return moved;
    }

    // The attempt of a check of the leadership has just ended, and its window begins at that moment.
    public Task WindowBeginsAsync() =>
        Eventually.HoldsAsync(() => Clock.HasTimerDueIn(Recovery), () => $"The window did not begin with the end of the attempt. {Describe()}");

    // The attempt of a call has just ended, and the provider does not return: the engine waits for it one more attempt, which
    // passes.
    public async Task PassOneMoreAttemptAsync()
    {
        await Eventually.HoldsAsync(() => Clock.HasTimerDueIn(Attempt),
            () => $"The engine set no end to its wait for a call whose token has fired. {Describe()}");
        Move(Attempt);
    }

    // Passes the attempt of the call that is out, and the one more that the engine waits for a call to which nothing is lent,
    // until the condition holds.
    public Task PassAttemptsAsync(Func<bool> until, string failure, int most = 2) =>
        PassAsync(Clock, Attempt, until, passed => $"{failure} after {passed} attempts. {Describe()}", most);

    // Passes the time given until the condition holds: as often as given at most, and each time once a timer is armed for it.
    // Returns how often.
    public static async Task<int> PassAsync(ControlledTime clock, TimeSpan time, Func<bool> until, Func<int, string> failure, int most = 2)
    {
        var passed = 0;
        while (passed < most && !until())
        {
            await Eventually.HoldsAsync(() => until() || clock.HasTimerDueIn(time), () => failure(passed));
            if (!until())
            {
                clock.Advance(time);
                clock.DeliverDueTimers();
                passed++;
            }
        }

        await Eventually.HoldsAsync(until, () => failure(passed));
        return passed;
    }

    // The close of the master ended and said that its store did not confirm the release, one attempt after its time at the most.
    // Nothing of the instance is left, and the provider, which returns only now, finds nobody who waits for it.
    public async Task ExpectNotReleasedAsync(Task closing, StuckCall release)
    {
        var failure = Assert.IsType<LatticeException>(await Eventually.EndsAsync(closing));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Contains("release of its leadership", failure.Message, StringComparison.Ordinal);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, Master.State);
        Assert.Equal(0, Master.Budget.Charged);

        await ReturnAsync(release);
        await Eventually.HoldsAsync(() => Provider.Released, "The provider did not return from the close of its session.");
        Assert.Equal(1, Provider.CloseCalls);
        ExpectOneCallAtATime();
    }

    // Until so many checkpoints in a row have failed; none once one has succeeded.
    public Task CheckpointFailuresAsync(int count, string when) =>
        Eventually.HoldsAsync(() => Master.GetLocalStatus().CheckpointFailures == count,
            () => $"{Master.GetLocalStatus().CheckpointFailures} checkpoints have failed in a row {when}, not {count}. {Describe()}");

    // The call for the base is out, and its checkpoint fails for it as the one of the number given in a row.
    public async Task FailCheckpointAsync(StuckCall call, int failures)
    {
        await call.BegunAsync();
        await PassAttemptsAsync(() => Master.GetLocalStatus().CheckpointFailures == failures, $"The checkpoint did not fail beside {call.Name},",
            call.MostAttempts);
    }

    // Passes the pause after so many failed checkpoints in a row: from 100 ms, doubled each time, up to the age.
    public async Task PassCheckpointPauseAsync(int failures)
    {
        var pause = TimeSpan.FromMilliseconds(Math.Min(100 * Math.Pow(2, failures - 1), Age.TotalMilliseconds));
        await Eventually.HoldsAsync(() => Clock.HasTimerDueIn(pause),
            () => $"The master did not pause for {pause} after {failures} failed checkpoints. {Describe()}");
        Move(pause);
    }

    // The store says that another master leads: this one ends at once, without an attempt or a window that has to pass.
    public async Task LoseLeadershipAsync(long id)
    {
        LoseNextAnswer();
        Provider.Confirming = _ => Task.FromResult(false);
        var write = Insert(id);
        await FaultsAsync("when it lost its leadership");
        await Eventually.EndsAsync(write);
    }

    public async Task FaultsAsync(string when)
    {
        await Eventually.HoldsAsync(() => Master.State == LatticeDatabaseStateEnum.Faulted, () => $"The master did not end {when}. {Describe()}");
        var refused = Assert.Throws<LatticeException>(() => Pieces.Get(1L));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    // The result of a call of the application that has nothing more to wait for. One that does not end is named, with what the
    // master does meanwhile.
    public async Task<T> ResultAsync<T>(Task<T> call, [CallerArgumentExpression(nameof(call))] string name = "")
    {
        await Eventually.HoldsAsync(() => call.IsCompleted, () => $"The call of the application did not end: {name}. {Describe()}");
        return await call;
    }

    // The next write is published at the position given, and the store holds as many entries.
    public async Task GoesOnAsync(long id, ulong position)
    {
        Assert.Equal(position, (await ResultAsync(Insert(id))).Position.Sequence);
        Assert.Equal((int)position, Provider.Journal.Count);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, Master.State);
        ExpectOneCallAtATime();
    }

    // The engine made no call beside one whose token had not fired, and sent no commit out of its place.
    public void ExpectOneCallAtATime()
    {
        Assert.False(Provider.CalledBesideAnother, "A call was made beside one whose token had not fired.");
        Assert.False(Provider.CameOutOfSequence, "A commit did not begin where the store ended.");
    }

    // Until the provider has returned from every call but as many as given.
    public Task ReturnedAsync(int but = 0) =>
        Eventually.HoldsAsync(() => Provider.CallsOut == but, () => $"Of the calls to the store {Provider.CallsOut} are out, not {but}.");

    public Task CloseAsync() => Master.CloseAsync().AsTask().WaitAsync(Bound);

    // What a master opened after this one says of the write: the state of its operation, and whether its entity is there.
    // A repeat of a write that is not there is taken.
    public async Task ExpectAfterReopenAsync(LatticeOperationId id, long key, bool committed)
    {
        (Provider.Committing, Provider.Answering, Provider.Confirming, Provider.LookingUp) = (null, null, null, null);
        await using var reopened = await DurableMaster.OpenAsync(Provider, Clock);
        var status = await reopened.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
        Assert.Equal(committed ? LatticeOperationStateEnum.Committed : LatticeOperationStateEnum.Unknown, status.State);
        var pieces = reopened.Set<PieceSchema.Piece>();
        Assert.Equal(committed, pieces.Get(key) is not null);
        Assert.Equal(committed ? 1 : 0, Provider.Journal.Count(entry => entry.OperationId == id));
        var repeat = await pieces.InsertAsync(PieceSchema.Of(key, 4), id).AsTask().WaitAsync(Bound);
        Assert.Equal(id, repeat.OperationId);
        Assert.Single(Provider.Journal, entry => entry.OperationId == id);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var held in _notBegun)
        {
            held.Release();
        }

        foreach (var call in _calls)
        {
            call.Return();
        }

        ReturnStore();
        var closing = Master.DisposeAsync().AsTask().WaitAsync(Bound);
        await closing.ConfigureAwait(_closeHeld ? ConfigureAwaitOptions.SuppressThrowing : ConfigureAwaitOptions.None);
    }

    private bool NothingUnderWay() => Master.UnderWay().UnderWay.Count == 0;

    private string Describe() =>
        $"It is {Master.State}, was asked {Asked} times and {Provider.CallsOut} calls to the store and {Provider.BaseCallsOut} for the base are out. The clock: {Clock.Describe()}.";

    private static LatticeException Failed(bool answers) => answers
        ? new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The store did not confirm.")
        : new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached.");
}
