using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

internal static class DurableMaster
{
    // Without the background workers, unless checkpoints are asked for: each then starts by itself once so many bytes of
    // journal or so old a change wait for it, the close makes one too, and both run on the clock given.
    public static async Task<EngineDatabase> OpenAsync(ControlledProvider provider,
        ControlledTime? time = null, Action<LatticeOperationId>? capture = null, TimeSpan? retention = null,
        TimeSpan? attempt = null, ControlledTime? leadership = null, TimeSpan? recovery = null, TimeSpan? interval = null,
        long? limit = null, Action? waitingForTurn = null, Action? beforeStoreCall = null, (long Bytes, TimeSpan Age)? checkpoints = null,
        Uri? listenUri = null)
    {
        var defaults = new LatticeDatabaseOptions();
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceProvider = provider,
            OperationSubmitting = capture,
            OperationRetention = retention ?? TimeSpan.FromMinutes(15),
            PersistenceAttemptTimeout = attempt ?? Bound,
            PersistenceRecoveryTimeout = recovery ?? TimeSpan.FromSeconds(30),
            LeadershipCheckInterval = interval ?? TimeSpan.FromSeconds(5),
            MemoryLimit = limit,
            CheckpointJournalBytes = checkpoints?.Bytes ?? defaults.CheckpointJournalBytes,
            CheckpointAge = checkpoints?.Age ?? defaults.CheckpointAge,
            ListenUri = listenUri,
        }, new EngineTestInputs
        {
            OperationTime = time,
            DeliveryTime = time,
            PositionWaitTime = time,

            // Apart: the time of a write passes while no check of the leadership comes due, and the other way round.
            LeadershipTime = leadership,
            WaitingForTurn = waitingForTurn,
            BeforeStoreCall = beforeStoreCall,
            CheckpointTime = checkpoints is null ? null : time,
            DisableBackgroundMaintenance = checkpoints is null,
        });

        await (listenUri is null ? master.OpenAsync().AsTask().WaitAsync(Bound) : ReplicationNodes.OpenListeningAsync(master));
        if (time is not null)
        {
            await WatchingAsync(time);
        }

        if (leadership is not null)
        {
            await WatchingAsync(leadership, waits: 1);
        }

        return master;
    }

    // A Durable master, not opened, of four segments and one MiB whose arena keeps no empty segment, so that a
    // test can fill its budget; on the allocator given, with the attempt timeout given or the default, and with its
    // checkpoints on the clock given or the system clock. With a worker they also start by themselves and at the close; the
    // maintenance then waits for the close, since it would make room in the budget.
    public static EngineDatabase WithFourSegments(ControlledProvider provider, LatticeSchema? schema,
        Func<CancellationToken, Task>? beforeRemovals = null, NativeAllocator? allocator = null, TimeSpan? attempt = null,
        ControlledTime? checkpointTime = null, bool worker = false) =>
        EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = schema,
            OpenTimeout = Bound,
            PersistenceAttemptTimeout = attempt ?? new LatticeDatabaseOptions().PersistenceAttemptTimeout,
        }, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = (4L * Segment) + (1024 * 1024), ReservedSegments = 0 },
            Allocator = allocator ?? new NativeAllocator(),
            DisableBackgroundMaintenance = !worker,
            BeforeMaintenanceWait = closing => closing.WaitHandle.WaitOne(),
            BeforeCheckpointRemovals = beforeRemovals,
            CheckpointTime = checkpointTime,
        });

    // A master of WithFourSegments, opened; without a schema, as a restart opens the store.
    public static async Task<EngineDatabase> OpenWithFourSegmentsAsync(ControlledProvider provider, LatticeSchema? schema,
        NativeAllocator? allocator = null)
    {
        var master = WithFourSegments(provider, schema, allocator: allocator);
        try
        {
            await master.OpenAsync().AsTask().WaitAsync(Bound);
            return master;
        }
        catch
        {
            await master.DisposeAsync();
            throw;
        }
    }

    // The master's own work on its store arms its first waits after the open returns (RunningDurableMaster.WatchStoreAsync):
    // the rotation and the retirement on the operation clock, the check of the leadership on its own, which a test may
    // make the same. A test waits for them before it takes a clock's next timer, counts its arms or moves it: a timer
    // armed after the clock was moved is due only when it moves again.
    public static Task WatchingAsync(ControlledTime clock, int waits = 2) =>
        Eventually.HoldsAsync(() => clock.ArmedTimers >= waits,
            () => $"The master's own work on its store armed {clock.ArmedTimers} timers on the clock it waits by, not {waits}.");

    public static async Task<LatticeException> FailureAsync(Task write, LatticeErrorEnum code, LatticeOperationId id)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
        Assert.Equal(code, failure.Error);
        Assert.Equal(id.IsValid ? id : null, failure.OperationId);
        return failure;
    }

    // Takes every slot of admission: the first delete is held inside its commit, and the others wait behind
    // it. With rollBack the store rolls the held commit back once it is released.
    public static async Task<Task<LatticeWriteResult>[]> FillAsync(
        EngineDatabase master, ControlledProvider provider, HeldEngineCallback held, bool rollBack = false)
    {
        var pieces = master.Set("Piece");
        provider.Committing = _ => held.HoldAsync();
        if (rollBack)
        {
            provider.Committing = async _ =>
            {
                await held.HoldAsync();
                throw new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back.");
            };
        }

        var writes = new Task<LatticeWriteResult>[CommitGroup.MaxOperations];
        writes[0] = pieces.DeleteAsync(1L).AsTask();
        await held.ReachedAsync(writes[0]);
        provider.Committing = null;
        for (var index = 1; index < writes.Length; index++)
        {
            writes[index] = pieces.DeleteAsync(index + 1L).AsTask();
        }

        return writes;
    }

    // Moves the clock of the leadership one step at a time, each once the master has armed a timer on it
    // beyond the count given, until the task ends; returns the time moved. The step covers every pause
    // between two attempts. The caller takes the count before the failure that starts the attempts.
    public static async Task<TimeSpan> DriveAsync(ControlledTime leadership, int arms, Task until, TimeSpan step)
    {
        var moved = TimeSpan.Zero;
        while (true)
        {
            await Eventually.HoldsAsync(() => until.IsCompleted || leadership.ArmCount > arms,
                "The master armed no timer for its next attempt.");
            if (until.IsCompleted)
            {
                return moved;
            }

            arms = leadership.ArmCount;
            leadership.Advance(step);
            moved += step;
            leadership.DeliverDueTimers();
        }
    }
}
