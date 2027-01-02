using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// The store of a Durable master on a server that requires a synchronous standby, as the PostgreSQL provider shows it to the
// engine. While the standby is away a commit may stand in the store and is not confirmed, the connection is dropped with
// it, and taking the store back over a new one is not confirmed either. The two clocks of the master move only when a test
// moves them; a window is one storage recovery wait on the clock of the leadership.
internal sealed class StoreWithStandby
{
    public static readonly TimeSpan Recovery = TimeSpan.FromSeconds(10);

    // Covers every pause between two attempts of the master.
    public static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    // The keys of the writes of PassWindowsAsync, which no test uses otherwise.
    private const long FirstMark = 1_000_000;

    private readonly ConcurrentQueue<LatticeOperationId> _ids = new();
    private volatile ServerStateEnum _state;
    private volatile bool _connected = true;
    private volatile bool _reaches;
    private volatile TaskCompletionSource? _back;
    private volatile Exception? _lastFailure;
    private volatile Exception? _lastAnswer;
    private HeldEngineCallback? _held;
    private Action? _afterCommit;
    private EngineDatabase? _master;
    private int _answers;
    private int _arms;
    private int _turnWaits;
    private long _marks;

    public StoreWithStandby()
    {
        Provider.Committing = CommittingAsync;
        Provider.Committed = Committed;
        Provider.LookingUp = _ => ThrowIfNotConnected();
        Provider.Removing = (_, _) => ThrowIfNotConnected();
        Provider.Confirming = ConfirmAsync;
    }

    private enum ServerStateEnum
    {
        Confirms,
        StandbyAway,
        Unreachable,
        LedByAnother,
    }

    public ControlledProvider Provider { get; } = new();

    // What a test gives the masters of this store (EngineTestInputs).
    public Action? BeforeReplyRecord { get; init; }

    public Action? BeforeToldRefusal { get; init; }

    public Action? BeforeToldAnswer { get; init; }

    // The clock by which a master sends its heartbeats. Null: it stands still.
    public ControlledTime? SilenceTime { get; init; }

    public Action? BeforeSendersWake { get; init; }

    // The clock of the admissions, of the attempts and of the generations.
    public ControlledTime Time { get; } = new();

    // The clock of the recovery and of the check of the leadership.
    public ControlledTime Leadership { get; } = new();

    // The ID of the last write that took a new one, on the master or on a child of this helper.
    public LatticeOperationId LastId => _ids.Last();

    public int WritesWithId => _ids.Count;

    // How often the store answered an attempt to take it back that it does not confirm.
    public int Answers => Volatile.Read(ref _answers);

    // What the last call to the store that failed threw.
    public Exception LastFailure => _lastFailure ?? throw new InvalidOperationException("No call to the store has failed.");

    // The last answer that the store does not confirm, whatever a call to it threw after that.
    public Exception LastAnswer => _lastAnswer ?? throw new InvalidOperationException("The store has not answered that it does not confirm.");

    // How often something of the master began to wait while something else of it used the store.
    public int TurnWaits => Volatile.Read(ref _turnWaits);

    // The standby goes away. A commit made from now on stands in the store, or never reaches it. An attempt to take the
    // store back is answered at once, or, as a server does it, only when the standby is back or the attempt is cancelled.
    public void LoseStandby(bool reaches = true, bool waits = false)
    {
        _reaches = reaches;
        _back = waits ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        _state = ServerStateEnum.StandbyAway;
    }

    // As LoseStandby, once the next commit, held meanwhile, is confirmed: what is written while it is held goes together
    // to the store that then does not confirm.
    public void LoseStandbyAfterTheNextCommit(HeldEngineCallback held, bool reaches = true)
    {
        Volatile.Write(ref _afterCommit, () => LoseStandby(reaches));
        Volatile.Write(ref _held, held);
    }

    public void ReturnStandby()
    {
        _state = ServerStateEnum.Confirms;
        _back?.TrySetResult();
    }

    // The connection ends without a commit in it: the next call sends nothing.
    public void Disconnect() => _connected = false;

    public void BecomeUnreachable()
    {
        _state = ServerStateEnum.Unreachable;
        _connected = false;
    }

    public void LoseToAnotherMaster()
    {
        _state = ServerStateEnum.LedByAnother;
        _connected = false;
    }

    // How often a group with the operation was given to the store.
    public int Sends(LatticeOperationId id) => Provider.Commits.Count(ids => ids.Contains(id));

    public async Task<EngineDatabase> OpenAsync(LatticeSchema? schema = null, bool listens = false, TimeSpan? admission = null,
        TimeSpan? interval = null, bool fourSegments = false, ulong? indexSeed = null)
    {
        _connected = true;
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = schema ?? PieceSchema.Schema,
            PersistenceProvider = Provider,
            ListenUri = listens ? LoopbackAddresses.NextListenUri() : null,
            OpenTimeout = Bound,
            OperationSubmitting = _ids.Enqueue,
            OperationAdmissionTimeout = admission ?? new LatticeDatabaseOptions().OperationAdmissionTimeout,

            // No attempt ends while a test moves the clock of the generations.
            PersistenceAttemptTimeout = TimeSpan.FromHours(1),
            PersistenceRecoveryTimeout = Recovery,
            LeadershipCheckInterval = interval ?? TimeSpan.FromDays(1),
        }, new EngineTestInputs
        {
            Arena = fourSegments ? new ArenaOptions { MemoryLimit = (4L * InstanceBudget.Segment) + (1024 * 1024), ReservedSegments = 0 } : null,
            IndexSeed = indexSeed,
            OperationTime = Time,
            LeadershipTime = Leadership,
            SilenceTime = SilenceTime,
            BeforeSendersWake = BeforeSendersWake,
            WaitingForTurn = () => Interlocked.Increment(ref _turnWaits),
            BeforeReplyRecord = BeforeReplyRecord,
            BeforeToldRefusal = BeforeToldRefusal,
            BeforeToldAnswer = BeforeToldAnswer,
            DisableBackgroundMaintenance = true,
        });

        await (listens ? ReplicationNodes.OpenListeningAsync(master) : master.OpenAsync().AsTask().WaitAsync(Bound));
        await WatchingAsync(Time);
        await WatchingAsync(Leadership, waits: 1);
        _arms = Leadership.ArmCount;
        _master = master;
        return master;
    }

    // A child of the master, or of the address of a link to it, whose requests wait for the master as long as a test needs, or
    // for the time given on a clock of the test: its writes on that of the delivery, its locks on that of the operations.
    public Task<EngineDatabase> OpenChildAsync(EngineDatabase master, Uri? address = null, TimeSpan? slowPeer = null, ControlledTime? delivery = null,
        ControlledTime? operations = null) =>
        ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = address ?? master.ListenUri,
            SlowPeerTimeout = slowPeer ?? ReplicationNodes.BeyondTheBound,
            SynchronizationTimeout = Bound,
            OperationSubmitting = _ids.Enqueue,
        }, new EngineTestInputs { Time = new StillTime(), DeliveryTime = delivery, OperationTime = operations });

    // Waits until the store answered once more that it does not confirm: the group in question was sent, and what is
    // written from now on waits behind it.
    public async Task NotConfirmedAsync(int answers = 0) =>
        await Eventually.HoldsAsync(() => Answers > answers, "The master did not learn that its store does not confirm.");

    // Moves the clock of the leadership one step at a time, each once the master has armed a timer on it since the last
    // step, until the task ends; returns the time moved. It goes no further than the end of the window under way: the master
    // has told everyone whom that window concerns, and only the answer may still be on its way. A clock that went on would
    // bring the next window near its end unseen, and the master would refuse what the test writes once the standby is back.
    public async Task<TimeSpan> DriveAsync(Task until)
    {
        var moved = TimeSpan.Zero;
        TimeSpan? end = null;
        while (true)
        {
            await Eventually.HoldsAsync(() =>
            {
                // A silence of the store that began with the end of the window before is as long as a window and is armed first:
                // the clock can have moved by one step when the window is.
                if (Leadership.LeftOf(Recovery) is { } left && (end is null || moved + left == end + Step))
                {
                    end = moved + left;
                }

                return until.IsCompleted || (moved < end && Leadership.ArmCount > _arms);
            }, () => $"What the test waits for did not end. The clock of the leadership moved by {moved}, and " +
                $"{(end is null ? "no window began" : $"the window ends at {end}")}. {Describe()}");
            if (until.IsCompleted)
            {
                return moved;
            }

            _arms = Leadership.ArmCount;
            Leadership.Advance(Step);
            moved += Step;
            Leadership.DeliverDueTimers();
        }
    }

    public async Task<TimeSpan> DriveAsync(Func<bool> until, string failure)
    {
        var holds = Eventually.HoldsAsync(until, failure);
        var moved = await DriveAsync(holds);
        await holds;
        return moved;
    }

    // Lets the write end, and returns what it reported.
    public async Task<LatticeException> DriveToFailureAsync(Task write, LatticeErrorEnum error, LatticeOperationId id)
    {
        await DriveAsync(write);
        return await FailureAsync(write, error, id);
    }

    // Lets the write that took the last new ID, and was sent to the store that does not confirm, end: its caller is told
    // that the outcome is unknown, and the master goes on. Returns the ID.
    public async Task<LatticeOperationId> TellAsync(EngineDatabase master, Task write)
    {
        var id = LastId;
        await DriveToFailureAsync(write, LatticeErrorEnum.IndeterminateOutcome, id);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        return id;
    }

    public async Task<T> DriveToResultAsync<T>(Task<T> write)
    {
        await DriveAsync(write);
        return await write;
    }

    // Lets so many windows end while the master has a group to settle. The mark of an end is a new write of an entity of its
    // own through the node, which is refused then. The clock moves once the mark of a child has reached the master, and with
    // it what the child was given before.
    public async Task PassWindowsAsync(EngineDatabase node, int windows)
    {
        for (var window = 0; window < windows; window++)
        {
            var queued = _master!.Counters.QueuedWrites;
            var mark = node.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(FirstMark + _marks++, 4)).AsTask();
            if (node != _master)
            {
                await Eventually.HoldsAsync(() => _master.Counters.QueuedWrites > queued,
                    () => $"The write that marks the end of a window did not reach the master. {Describe()}");
            }

            await DriveAsync(mark);
            var refused = await Assert.ThrowsAsync<LatticeException>(() => mark);
            Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        }
    }

    // The failure names what the store threw last, itself or as an inner exception at any depth.
    public void ExpectNamed(Exception failure) => ExpectNamed(failure, LastFailure);

    // As above, for the last answer of the store that it does not confirm.
    public void ExpectAnswerNamed(Exception failure) => ExpectNamed(failure, LastAnswer);

    private static void ExpectNamed(Exception failure, Exception named)
    {
        for (var inner = failure; inner is not null; inner = inner.InnerException)
        {
            if (ReferenceEquals(inner, named))
            {
                return;
            }
        }

        Assert.Fail($"What the store threw, '{named.Message}', is not in: {failure}");
    }

    // What the master is doing, for the failure of a wait.
    private string Describe()
    {
        var status = _master?.GetLocalStatus();
        return $"The master is {status?.State} with the reason {status?.Reason} and {status?.QueuedWrites} writes; the store " +
            $"answered {Answers} times that it does not confirm, and its last failure was '{_lastFailure?.Message}'.";
    }

    private static LatticeException ConnectionEnded() => new(LatticeErrorEnum.LeadershipLost, "The connection that held the store had ended.");

    private Task ThrowIfNotConnected() => _connected ? Task.CompletedTask : Task.FromException(Fail(ConnectionEnded()));

    private static LatticeException Unconfirmed() =>
        new(LatticeErrorEnum.IndeterminateOutcome, "The store did not confirm. A synchronous standby may be away.");

    private Exception Fail(Exception failure)
    {
        _lastFailure = failure;
        return failure;
    }

    private async Task CommittingAsync(CancellationToken token)
    {
        if (Interlocked.Exchange(ref _held, null) is { } held)
        {
            await held.HoldAsync();
        }

        if (!_connected)
        {
            throw Fail(ConnectionEnded());
        }

        if (_state == ServerStateEnum.StandbyAway && !_reaches)
        {
            _connected = false;
            throw Fail(Unconfirmed());
        }
    }

    // The commit stands in the store.
    private void Committed()
    {
        if (_state == ServerStateEnum.StandbyAway)
        {
            _connected = false;
            throw Fail(Unconfirmed());
        }

        Interlocked.Exchange(ref _afterCommit, null)?.Invoke();
    }

    // A session that never lost its connection still leads. Any other takes the store back, which commits something.
    private async Task<bool> ConfirmAsync(CancellationToken token)
    {
        if (_connected)
        {
            return true;
        }

        switch (_state)
        {
            case ServerStateEnum.Unreachable:
                throw Fail(new LatticeException(LatticeErrorEnum.Unavailable, "The store cannot be reached."));

            case ServerStateEnum.LedByAnother:
                return false;

            case ServerStateEnum.StandbyAway:
                await WaitForTheStandbyAsync(token);
                break;
        }

        _connected = true;
        return true;
    }

    private async Task WaitForTheStandbyAsync(CancellationToken token)
    {
        try
        {
            if (_back is { } back)
            {
                await back.Task.WaitAsync(token);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The server ends the wait of a cancelled commit without a confirmation.
        }

        var answer = Fail(Unconfirmed());
        _lastAnswer = answer;
        Interlocked.Increment(ref _answers);
        throw answer;
    }
}
