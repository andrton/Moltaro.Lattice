using System.Net.Sockets;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Following;

// How a child stays with its master once it has loaded (docs/design/milestone-1-engine-contract.md, "Coming back"): one
// Follower for each connection, one after the other, and between two of them the attempts to come back, with what the child
// holds or, once a master has said that it needs one, with a load (EngineDatabase.LoadAgainAsync). One task runs it. What
// belongs to a connection is made and ended with its follower; what outlives it is here or shared by all of them.
internal sealed class FollowingLoop
{
    // The attempts at a load that the memory of the child may refuse until the child is Ready.
    private const int LoadsWithinMemory = 2;

    private readonly EngineDatabase _database;

    private readonly OpenInstance _instance;

    private readonly MasterConnector _connector;

    // What the child says of itself when it holds nothing.
    private readonly HelloBody _hello;

    private readonly AdvisoryLocks _locks;

    private readonly InstanceLifecycle _lifecycle;

    private readonly MemoryBudget _budget;

    private readonly LatticeDatabaseOptions _options;

    private readonly EngineTestInputs? _inputs;

    private volatile Follower? _current;

    private volatile Task _following = Task.CompletedTask;

    // Why the child is not back, beside how its last connection ended: the last answer of a master that did not take it, or
    // what ended its load. None while there is neither.
    private volatile LatticeStatusReasonEnum _cause;

    // The failure behind the reason ReloadFailed, null with every other one.
    private volatile Exception? _loadFailure;

    // What the last attempt to come back failed with, until the child is back. Null before the first attempt has failed,
    // and when a master has answered the last one and refused it.
    private volatile Exception? _attemptFailure;

    // Whether the next attempt comes without a pause, and the pauses before the ones after it.
    private bool _atOnce = true;

    private RetryPause _pause;

    // The loads that the memory refused since the child was Ready.
    private int _refusedLoads;

    public FollowingLoop(EngineDatabase database, OpenInstance instance, MasterConnector connector, HelloBody hello, AdvisoryLocks locks,
        InstanceLifecycle lifecycle, MemoryBudget budget, LatticeDatabaseOptions options, EngineTestInputs? inputs)
    {
        _database = database;
        _instance = instance;
        _connector = connector;
        _hello = hello with { SchemaFingerprint = instance.Schema.Fingerprint };
        _locks = locks;
        _lifecycle = lifecycle;
        _budget = budget;
        _options = options;
        _inputs = inputs;
        _pause = connector.Pauses();
    }

    // The follower of the connection the child has, or had last; null while a load has none yet.
    public Follower? Current => _current;

    // The task of that follower.
    public Task Following => _following;

    // Why the child is without its master, which its status says until it is back. None while the connection stands.
    public LatticeStatusReasonEnum Loss
    {
        get
        {
            var cause = _cause;

            return cause != LatticeStatusReasonEnum.None ? cause : _current?.EndReason ?? LatticeStatusReasonEnum.None;
        }
    }

    // What ended the last load that failed for a cause of its own, until the child is Ready or a more exact reason explains
    // why it is not (LatticeStatusReasonEnum.ReloadFailed). Null when there is none.
    public Exception? LoadFailure => _loadFailure;

    // For the refusals of a child that has no master: why its last attempt did not reach one.
    public Exception? AttemptFailure => _attemptFailure;

    // The holds of the tests on the application.
    public Suspensions Suspensions { get; } = new();

    // For a connection that leads into the load of the parts, from where the master said. It ends with Follower.FollowAsync
    // or Follower.AbandonAsync.
    public Follower FollowerOf(DatabaseParts parts, MasterLink link, LoadEndBody end, CancellationToken closing) =>
        new(link, end, _instance.Forwarder!, _lifecycle, parts.Clock, parts.Received!, Suspensions, _budget, _options, _inputs, closing);

    // The child follows its master: from here on its writes and its lock requests go over the connection of the follower.
    // Before the child is Ready with a load, so that no write finds it without its master.
    public void Follow(Follower follower)
    {
        // First, so that no refusal after the next loss finds it.
        _attemptFailure = null;
        _locks.Attach(follower.Locks);
        follower.AttachWrites();
        _following = InstanceWorker.Start(follower.FollowAsync);
        _current = follower;
        Explain(LatticeStatusReasonEnum.None);
        _refusedLoads = 0;
    }

    // A load begins: the child lets go of the follower it had, which reaches the load before. That the last load failed is
    // true until one succeeds.
    public void BeginLoad()
    {
        _locks.Attach(null);
        _following = Task.CompletedTask;
        _current = null;

        if (_cause != LatticeStatusReasonEnum.ReloadFailed)
        {
            Explain(LatticeStatusReasonEnum.None);
        }
    }

    // Runs until the child closes or is faulted, and ends after the last connection has. A child that has been Ready never
    // gives up: it tries at once, and then after pauses that grow. Each loss and each failed attempt takes the next of these
    // steps, so that a master that accepts the child and loses it each time is not asked without a pause.
    public async Task RunAsync(CancellationToken closing)
    {
        while (true)
        {
            // Everything of the connection has ended after this: its sender, its receiver, its calls and its applying.
            await _following.ConfigureAwait(false);
            RenewPauses();

            var isBack = false;
            while (!isBack)
            {
                if (!_atOnce)
                {
                    await PauseAsync(_pause.Next(), closing).ConfigureAwait(false);
                }

                if (HasEnded)
                {
                    return;
                }

                _atOnce = false;
                isBack = await TryReturnAsync(closing).ConfigureAwait(false);
            }
        }
    }

    // Only a connection that served the child for a while begins the steps again.
    private void RenewPauses()
    {
        if (_current is { CaughtUp: true } last && last.Link.Age >= _options.LongestReconnectPause)
        {
            _atOnce = true;
            _pause = _connector.Pauses();
        }
    }

    // A child that closed or is faulted does not come back.
    private bool HasEnded => _lifecycle.Read().HasEnded;

    // Ends at its time, or when the child closes.
    private async Task PauseAsync(TimeSpan pause, CancellationToken closing)
    {
        try
        {
            await _connector.PauseAsync(pause, closing).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller finds the child closed.
        }
    }

    // One attempt: true once the child follows its master over a new connection, with what it has or with a new load. False
    // when it does not, for a reason that Loss says from then on, and when the child ends.
    private async Task<bool> TryReturnAsync(CancellationToken closing)
    {
        MasterLink? link = null;

        try
        {
            var hello = NextHello();
            var answer = await _connector.ReturnAsync(hello, closing).ConfigureAwait(false);

            if (answer.Link is null)
            {
                Refused(answer.Reason, hello.HoldsDatabase);
                return false;
            }

            link = answer.Link;
            Accepted();

            if (hello.HoldsDatabase)
            {
                GoOn(link, answer.End, closing);
            }
            else
            {
                await _database.LoadAgainAsync(this, link, closing).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception failure)
        {
            // The child follows nobody over this connection. A master keeps for the next attempt what a child lacks that
            // comes back, and nothing for one that has not had its load whole.
            link?.Reset();
            link?.ReleaseBacking();
            Failed(failure, accepted: link is not null);

            return false;
        }
    }

    // With the database the child serves it asks to go on from its position, and after every refusal but one asks so again:
    // the master it had can be back. Once a master has said that the child needs a load, and once the child has no database,
    // it asks for one.
    private HelloBody NextHello()
    {
        if (_lifecycle.Read().IsReloading || _cause == LatticeStatusReasonEnum.ReloadRequired)
        {
            return _hello;
        }

        var master = _current!.Link.Master;
        var position = _instance.Parts!.Clock.Position;

        return _hello with { DatabaseId = master.DatabaseId, History = master.History, Leadership = position.Leadership, Sequence = position.Sequence };
    }

    private void Refused(LatticeStatusReasonEnum reason, bool heldDatabase)
    {
        Explain(reason);
        _attemptFailure = null;

        if (reason != LatticeStatusReasonEnum.ReloadRequired)
        {
            // Somebody has to change something first.
            _pause.Rest();
        }
        else if (heldDatabase)
        {
            // The master is there, and it orders the children that load.
            _atOnce = true;
        }
    }

    // What a master answered before is over. That the child needs a load, or that its last one failed, is still true.
    private void Accepted()
    {
        if (_cause is LatticeStatusReasonEnum.MasterRefused or LatticeStatusReasonEnum.SchemaChanged)
        {
            Explain(LatticeStatusReasonEnum.None);
        }
    }

    // The master holds what the child lacks.
    private void GoOn(MasterLink link, LoadEndBody end, CancellationToken closing)
    {
        var parts = _instance.Parts!;

        // Before anything of the new connection is published: the leaderships that wrote what comes over it.
        var leaderships = link.Master.Leaderships;
        parts.Arena.Budget.ChangeHeadroom(leaderships.Bytes - parts.Clock.Leaderships.Bytes);
        parts.Clock.Continue(leaderships);

        var follower = FollowerOf(parts, link, end, closing);
        _instance.Forwarder!.Generation = end.Generation;
        Follow(follower);
    }

    // No master gave a valid answer, or the load of one that accepted the child failed. A child that still serves its
    // database keeps the reason it has.
    private void Failed(Exception failure, bool accepted)
    {
        _attemptFailure = failure;

        if (HasEnded || !_lifecycle.Read().IsReloading)
        {
            return;
        }

        if (BudgetRefusedException.IsCauseOf(failure))
        {
            Explain(LatticeStatusReasonEnum.Memory);

            if (++_refusedLoads == LoadsWithinMemory)
            {
                _database.FaultForMemory();
                return;
            }

            _database.Connect();
            _inputs?.AtReloadStep?.Invoke(ReloadStepEnum.Refused);
            return;
        }

        var cause = CauseOf(failure, accepted);

        // What a master answered stays until one answers again, and a failed load until one succeeds.
        if (cause == LatticeStatusReasonEnum.ReloadFailed
            || _cause is not (LatticeStatusReasonEnum.MasterRefused or LatticeStatusReasonEnum.SchemaChanged or LatticeStatusReasonEnum.ReloadFailed))
        {
            Explain(cause, failure);
        }

        _database.Connect();
    }

    // The one place that says why the child is not back. Whenever the reason is ReloadFailed its failure is there: it comes
    // before the reason and goes after it.
    private void Explain(LatticeStatusReasonEnum cause, Exception? failure = null)
    {
        if (cause == LatticeStatusReasonEnum.ReloadFailed)
        {
            _loadFailure = failure;
            _cause = cause;
        }
        else
        {
            _cause = cause;
            _loadFailure = null;
        }
    }

    // ReloadFailed is what none of the others explains. A frame that is not valid is a LatticeException with another code,
    // also where the reader of what it carries ends in an IOException (Protocol.Invalid, SchemaBinaryFormat.Read).
    private static LatticeStatusReasonEnum CauseOf(Exception failure, bool accepted) => failure switch
    {
        // The master stands and sent no byte in time.
        TimeoutException => LatticeStatusReasonEnum.MasterTimeout,

        // The connection itself ended, or could not be made.
        IOException or SocketException => LatticeStatusReasonEnum.ConnectionLost,

        // The time to connect passed. A load is cancelled by a close alone.
        OperationCanceledException when !accepted => LatticeStatusReasonEnum.ConnectionLost,

        // The master said in the catch-up that it closes (Follower.CatchUpAsync). What else ends a load as Unavailable is its
        // memory.
        LatticeException { Error: LatticeErrorEnum.Unavailable } => LatticeStatusReasonEnum.MasterClosed,

        // An answer to the Hello that is not valid.
        _ when !accepted => LatticeStatusReasonEnum.Unknown,
        _ => LatticeStatusReasonEnum.ReloadFailed,
    };
}
