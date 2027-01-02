using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Engine.Writes.Calls;

namespace Moltaro.Lattice.Engine.Persistence;

// What a Durable master has while it runs: its store, its own work on the store and its checkpoints. The open makes it and
// hands it the session with Ready; from then on nothing else releases the session. The close lets it finish its work before
// the listener stops (FinishWorkAsync) and release the store once the arena is freed (ReleaseAsync). After a fault it
// releases the store by itself, and the close joins that. Its state changes under the lock of the state (EngineDatabase).
internal sealed class RunningDurableMaster(ILatticePersistenceSession session, DatabaseParts parts, DurableStore store,
    Checkpoint checkpoint, LatticeDatabaseOptions options, TimeProvider time, InstanceEnd end)
{
    // The worker that starts the checkpoints, unless maintenance is off.
    private Task? _checkpointing;

    // Its own work on the store (WatchStoreAsync).
    private Task? _watching;

    // After a fault: the release of its store.
    private Task? _releasing;

    // Since when this instance ends, by the clock of the delivery: its close or its fault, whichever came first. Set once,
    // before anything of that end is waited for.
    private long? _endsSince;

    public DurableStore Store { get; } = store;

    public Checkpoint Checkpoint { get; } = checkpoint;

    public void Start(bool checkpoints, CancellationToken closing)
    {
        if (checkpoints)
        {
            _checkpointing = StartOwnWork(() => Checkpoint.RunWorkerAsync(closing));
        }

        // The check of the leadership and the rotation and retirement of the generations are no maintenance: the
        // first keeps a master from serving after it lost its store, the others keep the generations a child
        // stamps admitted and the receipts bounded.
        _watching = InstanceWorker.Start(WatchStoreAsync);
    }

    // The master's own work on its store until the close, each part on its own so that none holds up another: the
    // check of the leadership, the rotation of a due generation and the retirement of the expired ones
    // (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering").
    private Task WatchStoreAsync() => Task.WhenAll(
        StartOwnWork(Store.WatchLeadershipAsync),
        StartOwnWork(Store.RotateGenerationsAsync),
        StartOwnWork(Store.RetireGenerationsAsync));

    // Starts work that the master does for itself until its close, on its store or for its base. Nobody does that work
    // again, so a failure that ends it faults the master, unless the close has begun, and the close reports it.
    private Task StartOwnWork(Func<Task> work) => InstanceWorker.Start(async () =>
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Before the fault, one of whose steps can fail too.
            end.Keep(exception);
            if (!parts.Epochs.Lifecycle.Read().IsClosed)
            {
                parts.Coordinator.FaultStore(leavesTurn: false);
            }

            throw;
        }
    });

    public void BeginEnd() => _endsSince ??= time.GetTimestamp();

    // After a fault: lets the store go as soon as the turn in progress and the checkpoint in progress end, or fail to,
    // without waiting for the close, so that another master can open the store at once. A call that was given up is not
    // waited for. A release that could not begin is left to the close.
    public void ReleaseAfterFault()
    {
        BeginEnd();
        _releasing ??= InstanceWorker.Start(async () =>
        {
            try
            {
                // Side by side: each waits for a call of its own to end or to be given up.
                await Task.WhenAll(Store.EndAsync(), Checkpoint.StopAsync()).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // Not through InstanceEnd.RunAsync: also when this wait cannot be made, another master waits for the store.
                end.Keep(exception);
            }

            await ReleaseLeadershipAsync().ConfigureAwait(false);
        });
    }

    public async Task FinishWorkAsync()
    {
        // The checkpoint reads the arena and calls the session: it ends before either is let go. The
        // worker finishes the checkpoint in progress.
        await end.RunAsync(_checkpointing, static checkpointing => checkpointing).ConfigureAwait(false);

        // So does the master's own work on the store, which calls the session under its turn, and a call in a turn
        // whose caller stopped waiting (DurableStore.InTurnAsync).
        await end.RunAsync(_watching, static watching => watching).ConfigureAwait(false);

        // With no write left, the close saves what the base is still missing. A store that had ended has just left a call
        // without an answer: a save would cost the close another attempt, and the journal keeps what the base misses. No save
        // either when the store could not be ended.
        await end.RunAsync(this, static async master =>
        {
            if (await master.Store.EndAsync().ConfigureAwait(false) && master._checkpointing is not null)
            {
                await master.Checkpoint.SaveAtCloseAsync().ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    // Once no fault can begin a release any more.
    public Task ReleaseAsync() => _releasing ?? ReleaseLeadershipAsync();

    // Releases the leadership within OpenTimeout, and discards the connection that held it after that; on the system clock
    // the deadline, armed once, may end up to a millisecond early. No token of a caller reaches it, so its end is no
    // cancellation to anyone who waits for the close. A provider that does not return then is waited for one attempt more, or
    // for what the calls before have left of two: so they all take OpenTimeout and two attempts at most.
    private async Task ReleaseLeadershipAsync()
    {
        var attempt = options.PersistenceAttemptTimeout;
        var left = attempt + attempt - time.GetElapsedTime(_endsSince!.Value);
        var rest = TimeSpan.FromTicks(Math.Clamp(left.Ticks, 0, attempt.Ticks));
        CancellationTokenSource? deadline = null;
        try
        {
            deadline = new CancellationTokenSource(options.OpenTimeout, time);
        }
        catch (Exception exception)
        {
            // The release then has no time of its own: the provider discards its connection at once, within the attempt.
            end.Keep(exception);
        }

        try
        {
            await CloseSessionAsync(session, deadline?.Token ?? new CancellationToken(canceled: true), rest, time).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable,
                $"The durable store did not confirm the release of its leadership within {options.OpenTimeout}.", exception);
        }
        finally
        {
            deadline?.Dispose();
        }
    }

    // Also for an open that fails before it is Ready.
    public static Task CloseSessionAsync(ILatticePersistenceSession session, CancellationToken end, TimeSpan rest, TimeProvider time) =>
        ProviderCall.MakeAsync(async call =>
        {
            await session.CloseAsync(call.Token).ConfigureAwait(false);
            return true;
        }, end, rest, time);
}
