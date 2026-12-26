using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Child.Following;

// How a child stays with its master once it has loaded (docs/design/milestone-1-engine-contract.md, "Coming back"): one
// Follower for each connection, one after the other, and between two of them the attempts to come back. One task runs it.
// Whatever belongs to a connection is made and ended with its follower; what outlives it is here or shared by all of them.
internal sealed class FollowingLoop
{
    private readonly MasterConnector _connector;

    // What the child says of itself when it comes back, but for the position it has reached by then.
    private readonly HelloBody _hello;

    private readonly Forwarder _forwarder;

    private readonly AdvisoryLocks _locks;

    private readonly InstanceLifecycle _lifecycle;

    private readonly PositionClock _clock;

    private readonly ReceivedChanges _changes;

    // Of the instance, for what belongs to a connection, and of the load.
    private readonly MemoryBudget _budget;

    private readonly MemoryBudget _loadBudget;

    private readonly LatticeDatabaseOptions _options;

    private readonly EngineTestInputs? _inputs;

    private volatile Follower _current;

    private volatile Task _following = Task.CompletedTask;

    // For the child that has loaded over the link, whose Hello is given.
    public FollowingLoop(MasterConnector connector, HelloBody hello, MasterLink link, LoadEndBody end, Forwarder forwarder, AdvisoryLocks locks,
        InstanceLifecycle lifecycle, PositionClock clock, ReceivedChanges changes, MemoryBudget budget, MemoryBudget loadBudget, LatticeDatabaseOptions options,
        EngineTestInputs? inputs)
    {
        _connector = connector;
        _hello = hello with { DatabaseId = link.Master.DatabaseId, History = link.Master.History, SchemaFingerprint = link.Master.SchemaFingerprint };
        _forwarder = forwarder;
        _locks = locks;
        _lifecycle = lifecycle;
        _clock = clock;
        _changes = changes;
        _budget = budget;
        _loadBudget = loadBudget;
        _options = options;
        _inputs = inputs;
        _current = FollowerOf(link, end);
    }

    // The follower of the connection the child has, or had last: until the child is back, its loss is the state of the child.
    public Follower Current => _current;

    // The task of that follower.
    public Task Following => _following;

    // The holds of the tests on the application.
    public Suspensions Suspensions { get; } = new();

    // Once the child has caught up after its load, before it is Ready: follows the master over the connection of the load, so
    // that no write finds the child without it.
    public void Start(CancellationToken closing) => Follow(_current, closing);

    // Runs until the child closes or is faulted, and ends after the last connection has. A child that has been Ready never
    // gives up: it tries at once, and then after pauses that grow. Each loss and each failed attempt takes the next of these
    // steps, so that a master that accepts the child and loses it each time is not asked without a pause.
    public async Task RunAsync(CancellationToken closing)
    {
        var atOnce = true;
        var pause = _connector.Pauses();

        while (true)
        {
            // Everything of the connection has ended after this: its sender, its receiver, its calls and its applying.
            await _following.ConfigureAwait(false);

            // Only a connection that served the child for a while begins the steps again.
            if (_current.CaughtUp && _current.Link.Age >= _options.LongestReconnectPause)
            {
                atOnce = true;
                pause = _connector.Pauses();
            }

            var isBack = false;
            while (!isBack)
            {
                if (!atOnce)
                {
                    await PauseAsync(pause.Next(), closing).ConfigureAwait(false);
                }

                if (HasEnded)
                {
                    return;
                }

                atOnce = false;
                isBack = await TryReturnAsync(closing).ConfigureAwait(false);
                if (_current.IsRefused)
                {
                    pause.Rest();
                }
            }
        }
    }

    // A child that closed or is faulted does not come back.
    private bool HasEnded => _lifecycle.Read().RefusesReads;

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

    // One attempt: true once the child follows its master over a new connection. False when none was reached that gave a
    // valid answer, when the child has no memory for the connection, when the master refused it, which the state of the
    // child then says, and when the child ends.
    private async Task<bool> TryReturnAsync(CancellationToken closing)
    {
        MasterLink? link = null;

        try
        {
            var position = _clock.Position;
            var answer = await _connector.ReturnAsync(_hello with { Leadership = position.Leadership, Sequence = position.Sequence }, closing).ConfigureAwait(false);

            if (answer.Link is null)
            {
                _current.Refuse(answer.Reason);
                return false;
            }

            link = answer.Link;

            // Before anything of the new connection is published: the leaderships that wrote what comes over it.
            var leaderships = link.Master.Leaderships;
            _loadBudget.ChangeHeadroom(leaderships.Bytes - _clock.Leaderships.Bytes);
            _clock.Continue(leaderships);

            var follower = FollowerOf(link, answer.End);
            _forwarder.Generation = answer.End.Generation;
            Follow(follower, closing);
            _current = follower;

            return true;
        }
        catch (Exception)
        {
            // Nothing of the connection was published. The master keeps for the next attempt what the child lacks.
            link?.Reset();
            link?.ReleaseBacking();

            return false;
        }
    }

    private Follower FollowerOf(MasterLink link, LoadEndBody end) =>
        new(link, end, _forwarder, _lifecycle, _clock, _changes, Suspensions, _budget, _options, _inputs);

    // From here on the writes and the lock requests of the child go over the connection of the follower.
    private void Follow(Follower follower, CancellationToken closing)
    {
        _locks.Attach(follower.Locks);
        follower.AttachWrites();
        _following = InstanceWorker.Start(() => follower.FollowAsync(closing));
    }
}
