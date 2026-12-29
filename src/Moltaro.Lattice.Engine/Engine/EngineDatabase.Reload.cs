using System.Runtime.ExceptionServices;
using Moltaro.Lattice.Engine.Child;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;

namespace Moltaro.Lattice.Engine;

// How a child loads the database again in the same instance (docs/design/milestone-1-engine-contract.md, "Loading again"),
// on the task of its following (Child.Following.FollowingLoop), which asked for the load and tries again when it fails.
internal sealed partial class EngineDatabase
{
    // The position the last load that ended showed last, taken once its follower had ended and before the load went; null on
    // an instance that has not loaded again. Changed by the task of the following alone.
    internal LatticePosition? LastVisible { get; private set; }

    // Loads the database over the link of a master that accepted this child as one that holds nothing, and makes the child
    // Ready with it. The load the child still serves goes with the first frame of the new one and not before, and all of it
    // goes before anything of the new one is placed: there is never the memory of two. A failure passes through, with
    // nothing left of the new load. Before the first frame it leaves the child as it was.
    internal async Task LoadAgainAsync(FollowingLoop following, MasterLink master, CancellationToken closing)
    {
        var instance = _instance!;
        var first = await master.ReceiveFirstAsync(closing).ConfigureAwait(false);
        var clock = LeaveReady(instance, master.Master);
        following.BeginLoad();

        // Null when an earlier attempt has ended the old load.
        if (instance.Parts is not null)
        {
            await EndLoadAsync(instance, closing).ConfigureAwait(false);
        }

        // The schema is that of the instance, as the handshake made sure: only the counts are new.
        var (_, counts) = await ChildLoad.ReceiveSchemaAsync(master, first, _budget.Limit, closing).ConfigureAwait(false);
        var parts = BuildLoad(instance.Schema, clock, child: true, prepared: null);

        try
        {
            await LoadAsync(following, parts, master, counts, Serve, closing).ConfigureAwait(false);
        }
        catch
        {
            // From its publication on the load belongs to the instance: the close frees it, or the next load.
            if (instance.Parts != parts)
            {
                lock (_writes)
                {
                    FreeLoad(parts);
                }
            }

            throw;
        }

        // The reads that waited for the load, and then the waits for a position.
        _reloads.End();
        clock.WakeAll();

        void Serve(Follower follower, CatchUpReport report)
        {
            Reach(ReloadStepEnum.CaughtUp);

            PublishLoad(instance, parts, report);
            Reach(ReloadStepEnum.Published);

            ServeLoad(following, follower);
        }
    }

    // From here on no read and no write begins, and the waits for a position go on with the clock of the new load, which
    // this returns. The child is Loading, also when it has been without a load since an earlier attempt.
    private PositionClock LeaveReady(OpenInstance instance, in HelloBody master)
    {
        var clock = ClockOf(master.History, master.Leaderships, child: true);

        lock (_stateLock)
        {
            if (_lifecycle.Read().IsClosed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            if (!_lifecycle.Read().IsReloading)
            {
                // The follower has ended, so nothing is published after this.
                LastVisible = instance.Clock.Position;
                _reloads.Begin();
            }

            _lifecycle.BeginReload();
        }

        // After the mark: a wait that finds the new clock does not take it for one that is served.
        instance.GoOnWith(clock);

        return clock;
    }

    // Ends the load the child served, once no read enters it any more, and frees all of it.
    private async Task EndLoadAsync(OpenInstance instance, CancellationToken closing)
    {
        var parts = instance.Parts!;
        Reach(ReloadStepEnum.Marked);

        // The worker of the maintenance ends when it finds the child not Ready. A turn of it that failed can have faulted the
        // child, and the close then frees this load.
        if (_maintaining is { } maintaining)
        {
            await maintaining.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _lifecycle.Read().ThrowIfEnded();

        // Holds no lock and no thread. It has no limit: the callback of a view ends when it ends (exception X6).
        await parts.Epochs.EndAsync(closing).ConfigureAwait(false);
        Reach(ReloadStepEnum.Swept);

        Exception? failure;
        lock (_writes)
        {
            failure = FreeLoad(parts);
            instance.LetGo();
        }

        Reach(ReloadStepEnum.Freed);

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    // A position never goes back within the leadership that wrote it: a load that ends before the last one this child has
    // shown is not of the history it claims. Another leadership can have begun before that position, and another history
    // compares with nothing.
    private void CheckAgainstLastVisible(PositionClock clock, in LoadEndBody end)
    {
        if (LastVisible is { } last && last.History == clock.History && last.Leadership == clock.Leaderships.Current && end.Readiness < last.Sequence)
        {
            throw Protocol.Invalid($"The master ended its load at the sequence {end.Readiness}, before the position {last} that this child has had from it.");
        }
    }

    // The new load becomes that of the instance and of its sets. A close that came meanwhile wins, and the load is freed
    // where it was made.
    private void PublishLoad(OpenInstance instance, DatabaseParts parts, CatchUpReport report)
    {
        lock (_stateLock)
        {
            if (_lifecycle.Read().IsClosed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            instance.Serve(parts);
            CatchUp = report;
        }
    }

    // The follower runs also for a child that has closed: it is what ends its connection.
    private void ServeLoad(FollowingLoop following, Follower follower)
    {
        lock (_stateLock)
        {
            following.Follow(follower);

            if (!_lifecycle.Read().IsClosed)
            {
                BecomeReady();
            }
        }
    }

    // For the loop: the child has nothing to serve and looks for its master, until the next load begins.
    internal void Connect()
    {
        lock (_stateLock)
        {
            _lifecycle.Enter(LatticeDatabaseStateEnum.Connecting);
        }
    }

    // For the loop: the memory of the child does not hold its database. Nothing of a load is there.
    internal void FaultForMemory()
    {
        lock (_writes)
        {
            _lifecycle.TryFault();
        }

        Fault();
    }

    // Outside every lock.
    private void Reach(ReloadStepEnum step) => _testInputs?.AtReloadStep?.Invoke(step);
}
