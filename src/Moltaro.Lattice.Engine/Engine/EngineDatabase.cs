using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Binding;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Child;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Locks;
using Moltaro.Lattice.Engine.Maintenance;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Sets;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Allocation;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine;

// The database of the engine: an ILatticeDatabase over the native arena, the table of root entries and the
// root layouts of this assembly, with the primary and the secondary indexes. It is what the public contract
// runs on: LatticeDatabase opens it. A Durable master owns its provider session and opens the stored
// catalog (EngineDatabase.Persistence.cs). A master inserts, reads, replaces, upserts and
// deletes entities by primary key and searches them by an index, by class and by name, for many callers at
// once through its write coordinator, and that accepts children at a ListenUri; or a child that loads the
// whole database of its master over TCP, serves its reads, follows the writes of its master, and forwards
// its own writes to its master, each returning once this child has applied it. This type holds the life of
// an instance, its states, its open and its close, and hands every operation to its parts; each member says
// what it does, the parts what they guarantee. The state of the instance is one word (Lifecycle.InstanceLifecycle),
// which every decision of an outcome reads.
//
// What the parts do, and where. The entity types and their reads are in Entities (EntityTable, one for
// each entity type, with its root layout), the text entries of Dictionary strings in the arena
// (Storage.Text.TextTable, which only writes use), the primary indexes in Indexes (PrimaryIndex), the
// writes in Writes (WriteCoordinator, which runs them under the lock of the writes and groups them for
// the persistence step, and WriteExecutor, which prepares and publishes them), the protection of reads
// by epochs, what is retired and the barrier of the close in Protection, the history and the sequence in
// Positions (PositionClock), the sets of the public interfaces in Sets, what a master gives its children
// in Children, the tail of the transactions it holds for them in Delivery, how a child loads in Loading,
// how it follows its master in Following, and how it forwards its writes in Forwarding. What an open
// database is made of is held as one (OpenInstance), with the data of its load as its Parts
// (DatabaseParts), which a child replaces when it loads again (EngineDatabase.Reload.cs); the network of a
// master and of a child is kept beside it. What only the tests of the engine and the measurement program
// reach is in EngineDatabase.TestAccess.cs.
//
// The order of the locks and of the lifetimes. The database has two locks: the lock of the state,
// for an open and a close that race; and the lock of the writes (WriteCoordinator, which says
// what it protects), under which writes are admitted, prepared, handed to the persistence step and
// published, under which a drain or a count of the counters runs, under which the capture of a child
// starts and ends and its acknowledgments release the tail on a master, and under which a root is
// placed and a transaction applied on a child, and under which a maintenance step runs. It is held
// for synchronous work in memory only. The lock of the state is taken alone. No thread that holds a
// lock takes the other one. The master listener's connection lock and the child follower's
// suspension lock are each taken alone, and so is the lock of the turn of the store (Writes.StoreTurn).
// The gate of the writes of unknown outcome (Locks.AdvisoryLocks) is taken inside the lock of the writes, inside the
// gate of a segment of names, or alone, and nobody who holds it takes another lock.
// The two readings of the tests, InspectHeld and UnderWay, take the locks of the parts they read inside the lock of the
// writes: no thread that holds one of those locks takes the lock of the writes.
// The lock of the replies owed to one child (Delivery.RecordedReplies) is the last one taken: inside the
// lock of the writes by the publishing thread, inside the gate of the child's cursor by its sender, or
// alone. One lock protects the child's queue and pending requests.
// Returning a request body under that lock may take the budget's notification lock.
// No lock is held while bytes are sent or received.
// A read takes none: it enters the protection of reads, which is no lock and never waits for the publishing
// thread, and nothing is taken inside it. What a read can reach lives at least as long as the read: a write
// unlinks it and retires it, and the publishing thread frees it only once the reads that entered before have
// left (RetiredMemory); the close frees the arena only after the reads and the operations counted by
// CloseBarrier have ended, and a child that loads again frees its old one only after its reads have left for
// good (ReadEpochs.EndAsync). A protected view runs the application's callback inside that protection.
// The callback must return promptly without waiting, performing I/O or calling any database.
//
internal sealed partial class EngineDatabase : ILatticeDatabase, IWriteBatchExecutor
{
    private readonly LatticeDatabaseOptions _options;

    // Guards the changes of the state: an open and a close that race.
    private readonly Lock _stateLock = new();

    private readonly CloseBarrier _barrier;

    // The lock of the writes: one for the life of the instance, whatever load it protects (DatabaseParts.Writes).
    private readonly Lock _writes = new();

    // What a test of the engine gave besides the options (the second Create); null for every other
    // instance, which uses what each null member of EngineTestInputs stands for.
    private readonly EngineTestInputs? _testInputs;

    // The phase and the marks (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance"). Read without a
    // lock. The phase changes, and Closed is set, under the lock of the state; Faulted is set under the lock of the writes.
    private readonly InstanceLifecycle _lifecycle;
    private readonly AdvisoryLocks _locks;

    // Where the reads of a child wait while it loads again. Nothing waits there on a master.
    private readonly ReloadWaits _reloads;

    // The close, once a call has begun it: completes when the arena has been freed. Set under the lock
    // of the state by the call that sets Closed, and never changed afterwards.
    private TaskCompletionSource? _closed;

    // The first failure on the way out of this instance, which its close reports (KeepFailure).
    private Exception? _failure;

    // What the open database is made of (OpenInstance). Published by the open before the state becomes
    // Ready, which a member reads first, and let go of by the close once it has freed the arena
    // (FreeAfterOperationsAsync); a member reads it once (Part, ReadyParts).
    private OpenInstance? _instance;

    // The network of the instance, set under the lock of the state and let go of only by the close: the
    // listener of a master with a ListenUri, set by the open while it is inside the barrier of the close,
    // so that a close that begins meanwhile finds it once the open has left the barrier; and on a child,
    // while it loads, the connection to its master, set when the master accepted the child, and the end of
    // the task of its open, made when the open begins.
    private ChildListener? _listener;

    private MasterLink? _master;

    private TaskCompletionSource? _loaded;

    // On a child that is Ready: how it stays with its master, with the connection it has, and the task that
    // does, which the close waits for. Set under the lock of the state before the state becomes Ready, and let
    // go of only by the close.
    private volatile FollowingLoop? _followingLoop;

    private Task? _following;

    // The number of this instance, by which a master knows a child that comes back while its earlier connection still stands.
    private readonly Guid _number = Guid.NewGuid();

    // Registered at Ready under the state lock. Only admitted turns touch the parts; close
    // joins the cadence outside that lock before returning the arena.
    private Task? _maintaining;

    // Close ends the open, following and the maintenance wait. An integrity fault
    // on a following child also ends both loops, including suspended application.
    private readonly CancellationTokenSource _closing = new();

    // The memory budget of the instance, which every structure of its parts charges
    // (docs/design/storage-and-maintenance.md, "The memory budget"); its limit is set at the open, and the
    // close clears it.
    private readonly MemoryBudget _budget;

    // The seed of the hashes of the primary indexes, the text table and the collections, from the random source of the system,
    // so that nobody who does not know it can choose keys or texts that share a hash. Never stored, sent or shown: two
    // instances with the same data may enumerate it in another order. One for every load of a child: a read that waits for the
    // next load goes on with the hash of its key (Entities.EntityKey).
    private readonly ulong _seed;

    // An instance for the options, which Check has accepted, without opening it: LatticeDatabase.Create, and
    // the Create of the tests with their inputs.
    internal EngineDatabase(LatticeDatabaseOptions options, EngineTestInputs? testInputs)
    {
        _options = options;
        _testInputs = testInputs;
        _seed = testInputs?.IndexSeed ?? DrawSeed();
        _budget = new MemoryBudget { BeforeArrayRetirement = testInputs?.BeforeArrayRetirement };
        _barrier = new CloseBarrier(this);
        _lifecycle = new InstanceLifecycle(this);
        _locks = new AdvisoryLocks(options, _lifecycle, testInputs?.OperationTime ?? TimeProvider.System, () => _followingLoop?.AttemptFailure);
        _reloads = new ReloadWaits(_lifecycle, options.ReloadReadTimeout, testInputs?.ReloadReadTime ?? TimeProvider.System, () => _followingLoop?.LoadFailure);
    }

    // Both entry points check the options without touching the store or the network.
    internal static void Check(LatticeDatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
    }

    public LatticeDatabaseStateEnum State => _lifecycle.Read().State;

    public ILatticeLocks Locks => _locks;

    public LatticeSchema Schema
    {
        get
        {
            ThrowIfNotOpen();

            return Part(_instance).Schema;
        }
    }

    public LatticePosition Position => ReadyParts().Clock.Position;

    // The address the master listens at, with the port the system chose for port 0; null for a master
    // without ListenUri and for a child.
    public Uri? ListenUri
    {
        get
        {
            ThrowIfNotReady();

            return _options.ListenUri is null ? null : Part(_listener).Address;
        }
    }

    // Served on a master and on a child: a master has applied every position it gave out; a child has applied
    // every position of its history up to the one it is at, and a wait for a later one ends when it applies
    // it or at its timeout, also over a loss of the master and the return to it (Positions.PositionClock). It
    // throws at the call only a mistake of its arguments; the state of the database, a close, a fault and
    // another history come through its task, also when no wait is needed.
    public ValueTask WaitForPositionAsync(LatticePosition position, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (!position.IsValid)
        {
            throw new ArgumentException("The default value is not a position.", nameof(position));
        }

        if (timeout is { } requested && !LatticeDatabaseOptions.IsFiniteTimeout(requested))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The timeout must be finite and positive.");
        }

        return WaitAfterChecksAsync(position, timeout ?? _options.SynchronizationTimeout, cancellationToken);
    }

    // The wait of WaitForPositionAsync for a position, once the call has checked its arguments: every
    // failure, also one that needs no wait, comes through the task (WaitForPositionAsync). In a Release build
    // an asynchronous method allocates nothing when it completes within its call: its state machine is a
    // struct on the stack. A Debug build makes the state machine a class and allocates it at every call.
    private async ValueTask WaitAfterChecksAsync(LatticePosition position, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await ClockOfWait(cancellationToken).WaitAsync(position, timeout, cancellationToken).ConfigureAwait(false);
    }

    // The clock that decides a wait for a position (PositionClock.WaitAsync). Before the parts are made,
    // and once the close has let go of them, there is none, and the wait is decided here as the clock
    // decides it at the call: the token, then the state. The parts are made before the instance is Ready
    // and let go of only after it is Closed, so a state that refuses nothing finds them.
    private PositionClock ClockOfWait(CancellationToken cancellationToken)
    {
        if (_instance is { } instance)
        {
            return instance.Clock;
        }

        var state = _lifecycle.Read();

        cancellationToken.ThrowIfCancellationRequested();
        state.ThrowIfNotReady();

        return Part(_instance).Clock;
    }

    // Opens the database. A master compiles the root layout of every entity type, makes the parts of an
    // empty database, listens at its ListenUri when it has one, and becomes Ready. A Durable
    // master waits for its provider before this work, and every master for the lookup of a host name in
    // its ListenUri; without either the open completes at the call. A child loads the database of its
    // master (OpenChildAsync). The root layout of every entity type is compiled before any data is
    // admitted. A fixed part larger than one block fails the open with InvalidSchema. A failure or cancellation closes the
    // instance, and the call completes once the close has. Before the open an operation is Unavailable.
    public ValueTask OpenAsync(CancellationToken cancellationToken = default)
    {
        var child = _options.Role == LatticeRoleEnum.Child;

        lock (_stateLock)
        {
            var state = _lifecycle.Read();

            if (state.IsClosed)
            {
                return ValueTask.FromException(new ObjectDisposedException(GetType().FullName));
            }

            if (state.Phase != LatticeDatabaseStateEnum.Created)
            {
                return ValueTask.FromException(new InvalidOperationException("The database has already been opened."));
            }

            _budget.Open(MemoryLimitInForce());
            _lifecycle.Enter(child ? LatticeDatabaseStateEnum.Connecting : LatticeDatabaseStateEnum.Loading);

            if (child)
            {
                _loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        if (child)
        {
            return new ValueTask(OpenChildAsync(cancellationToken));
        }

        return OpenMasterAsync(cancellationToken);
    }

    public ILatticeSet<TEntity> Set<TEntity>()
        where TEntity : class
    {
        ThrowIfNotOpen();

        // A class that does not bind throws from the factory, and nothing is kept for it.
        var instance = Part(_instance);

        return (ILatticeSet<TEntity>)instance.ClassSets.GetOrAdd(typeof(TEntity), static (_, instance) => ClassSetOf<TEntity>(instance), instance);
    }

    public ILatticeSet Set(string entityName)
    {
        ArgumentException.ThrowIfNullOrEmpty(entityName);
        ThrowIfNotOpen();

        var instance = Part(_instance);

        return instance.Schema.TryGetEntityType(entityName, out var entityType)
            ? instance.RecordSets[entityType]
            : throw new LatticeException(LatticeErrorEnum.BindingFailed, $"The schema has no entity type '{entityName}'.");
    }

    // The batch of the core, whose members this database encodes as they are added (EncodeRoot) and executes
    // when it is committed (ExecuteAsync). Its input is charged to the budget of the instance as it is added
    // (TryReserveInput).
    public ILatticeWriteBatch CreateWriteBatch()
    {
        ThrowIfNotOpen();

        return new WriteBatch(Part(_instance).Schema, this);
    }

    // The root of a member of a write batch, encoded when it is added, on the thread of the caller and
    // outside every lock (Entities.RootValues.Export). A collection above its bound is refused at Add,
    // as it is before a single write is submitted (RootValues.CheckCollectionBounds). A delete carries
    // an empty root body.
    // ObjectDisposedException once the database is closed, for every kind of member.
    bool IWriteBatchExecutor.IsClosed => IsClosed;

    ReadOnlySequence<byte> IWriteBatchExecutor.EncodeRoot(LatticeEntityType entityType, object?[]? values)
    {
        var table = Part(_instance).Operations[entityType].Table;

        if (values is null)
        {
            return ReadOnlySequence<byte>.Empty;
        }

        var layout = table.Layout;
        if (layout.Structure.HoldsCollections)
        {
            RootValues.CheckCollectionBounds(layout, values);
        }

        return RootValues.Export(layout, entityType, values);
    }

    // The input of a batch builder in the budget of the instance (Access.Batches.BatchInputCharge): false,
    // with nothing reserved, when the instance cannot hold it, its close included. A refusal first frees what is
    // retired and no read can reach, then tries once more, on a child after it gave back what it keeps idle
    // (MemoryBudget.TryReserveTakingIdle). It does not wait for the reads that hold the rest: a
    // builder adds on the caller's thread, with no token, and that thread may itself be inside a read.
    bool IWriteBatchExecutor.TryReserveInput(long bytes)
    {
        if (_budget.TryReserve(bytes))
        {
            return true;
        }

        if (_instance is not { } instance)
        {
            return false;
        }

        instance.Parts?.Coordinator.FreeRetired();

        return _budget.TryReserveTakingIdle(bytes);
    }

    void IWriteBatchExecutor.ReleaseInput(long bytes) => _budget.Release(bytes);

    // Binds the update to the layout of its entity type and returns the encoded length of its commands,
    // which the batch charges as its estimate.
    long IWriteBatchExecutor.CheckUpdate(LatticeEntityType entityType, UpdateInput update)
    {
        ThrowIfNotOpen();
        var layout = Part(_instance).Operations[entityType].Table.Layout;
        RootValues.BindUpdate(layout, update);
        return UpdateCommands.Length(layout.Structure, update.Commands);
    }

    // The commit of a write batch of the core: its members, each key in the form of its entity type
    // (Sets.KeyArgument), go on a master to the write coordinator as one write
    // (Writes.WriteCoordinator.SubmitBatchAsync), and on a child to its master as one request
    // (Child.Forwarding.Forwarder.WriteBatchAsync), which returns the charge of the input at the reply of
    // the master, but that of its roots, which its request refers to and releases with itself. The close, and
    // every refusal, come through the task. A batch whose parts the close has let go of is refused at the call:
    // its token, then Closed.
    ValueTask<LatticeWriteResult> IWriteBatchExecutor.ExecuteAsync(ArraySegment<WriteBatchOperation> operations, BatchInputCharge charge,
        LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        var instance = _instance;

        if (instance is null)
        {
            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<LatticeWriteResult>(cancellationToken)
                : ValueTask.FromException<LatticeWriteResult>(new ObjectDisposedException(GetType().FullName));
        }

        var members = new BatchMember[operations.Count];
        object?[]? attempted = null;

        for (var place = 0; place < members.Length; place++)
        {
            ref readonly var operation = ref operations.AsSpan()[place];
            var table = instance.Operations[operation.EntityType].Table;

            // Reuse the builder's declared values. The child needs only a key
            // that a unique refusal could name once it has sent the batch.
            if (instance.Forwarder is not null && table.HasUniqueIndex && operation.Kind != WriteKindEnum.Delete)
            {
                attempted ??= new object?[members.Length];
                attempted[place] = operation.Key;
            }

            var key = KeyArgument.OfNormalized(table, operation.Key);
            members[place] = new BatchMember(operation.Kind, table, key, operation.Expected, operation.Root,
                operation.Update, operation.InputWidths);
        }

        if (instance.Forwarder is not { } forwarder)
        {
            return instance.Parts!.Coordinator.SubmitBatchAsync(members, charge, repeatOf, cancellationToken);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return forwarder.WriteBatchAsync(members, attempted, charge, OperationId(repeatOf), cancellationToken);
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<LatticeWriteResult>(exception);
        }
    }

    // The close is one operation: the first call, of this or of DisposeAsync, begins it, and every later one waits for the
    // same task, so no call completes before the arena is freed. The token ends only the wait of its call. How the network
    // ends is said in Children.ChildListener and Child.Forwarding.Forwarder. A suspension of the application held at the
    // close does not keep it from completing.
    //
    // The steps, in the order of the code, here and in FreeAfterOperationsAsync:
    // 1. Under the lock of the state, make the close task and set Closed in the lifecycle. From then on
    //    a new read and a new submission on a child are refused, and a pending position wait decides by
    //    Closed (docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance").
    // 2. Under the same lock, the read mark (ReadEpochs.Close), after Closed is visible: a read that
    //    entered before it keeps its epoch, which step 8 waits for. On a master the close barrier
    //    refuses new submissions and tracks those already admitted until they reach their outcome.
    // 3. Outside the lock of the state, wake all position waiters (PositionClock.WakeAll).
    // 4. The open of a child in progress is cancelled: it ends at its next wait, or at its next
    //    placement, which the barrier refuses.
    // 5. Close the child's barrier only now, so application of the master's changes can continue
    //    until the child is Closed. For either role, wait for the operations inside the barrier to end.
    // 6. On a Durable master the checkpoint in progress ends, then its other work on the store, and a last checkpoint
    //    saves what the base is missing, unless the store had ended (Persistence.Checkpoint.SaveAtCloseAsync). A call
    //    that was given up is not waited for. Stop the listener after step 5, or join the stop a fault began. The open of
    //    a master is an operation while it starts its listener, and an orderly finish first sends the child every reply
    //    of its admitted writes.
    // 7. The open of a child ends, then its following with a load in progress, whose own memory that load
    //    frees, then its connection to the master closes; the master is not waited for.
    // 8. The reads that entered before the mark leave: after the network, whose copies of roots read
    //    inside the protection and leave it once their connections end.
    // 9. Under the lock of the writes drain retirements if safe, and free the entire arena.
    //    No read and no write can reach it any more. A recovery that its open gave up can still come to that lock, and
    //    looks first whether it was ended (Persistence.DurableRecovery).
    // 10. The parts of the database are let go of, so that an instance kept alive holds none of them.
    // 11. The close completes, with the first failure of a step when one failed: every step from 3 on runs
    //     whatever became of the one before. A failure before the close counts too: of a step of the fault
    //     (Fault), and of the master's own work that faulted it (WriteCoordinator.StartOwnWork).
    public ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource closed;
        long? readMark = null;
        Task? masterOperationsEnded = null;

        lock (_stateLock)
        {
            if (_closed is null)
            {
                _closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _lifecycle.TryClose();
                _endsSince ??= DeliveryTime.GetTimestamp();

                // Without parts nothing can be read, and none are published any more (Build, PublishLoad).
                readMark = _instance?.Parts?.Epochs.Close() ?? 0;

                if (_options.Role == LatticeRoleEnum.Master)
                {
                    masterOperationsEnded = _barrier.Close();
                }
            }

            closed = _closed;
        }

        if (readMark is { } mark)
        {
            RunSteps(
                static database => database._testInputs?.AfterCloseStatePublication?.Invoke(),
                static database => database._locks.Stop(),
                static database => database._reloads.End(),

                // Steps 3 to 5 (see above).
                static database => database._instance?.Clock.WakeAll(),
                static database => database._instance?.Parts?.Coordinator.WakeAdmissions(),
                static database => database._closing.Cancel());

            _ = FreeAfterOperationsAsync(masterOperationsEnded ?? _barrier.Close(), mark, closed);
        }

        var task = closed.Task;

        return task.IsCompleted ? new ValueTask(task) : new ValueTask(task.WaitAsync(cancellationToken));
    }

    public ValueTask DisposeAsync() => CloseAsync();

    public void Dispose() => CloseAsync().AsTask().GetAwaiter().GetResult();

    // Runs the steps of a fault or of a close in their order, each whatever became of the one before. A step is given the
    // instance and captures nothing, so only its first run makes a delegate: a fault can come of a want of memory.
    private void RunSteps(params ReadOnlySpan<Action<EngineDatabase>> steps)
    {
        foreach (var step in steps)
        {
            try
            {
                step(this);
            }
            catch (Exception exception)
            {
                KeepFailure(exception);
            }
        }
    }

    // Keeps the failure for the close to report, unless there is none or one came before it.
    private void KeepFailure(Exception? failure) => Interlocked.CompareExchange(ref _failure, failure, null);

    internal bool TryRunMaintenanceTurn()
    {
        if (_testInputs?.ObserveMaintenanceTurn is not { } observe)
        {
            return TryRunMaintenanceStep(static parts => parts.Maintenance.Step(parts), automatic: true);
        }

        var started = Stopwatch.GetTimestamp();
        MaintenanceTurnSample sample = default;
        var admitted = TryRunMaintenanceStep(parts => sample = parts.Maintenance.Step(parts), automatic: true);
        observe(sample with { Admitted = admitted, ElapsedTicks = Stopwatch.GetTimestamp() - started });
        return admitted;
    }

    // Counts the attempt before reaching the parts so that close cannot free them while it runs.
    // Runs the bounded action under the lock of the writes, without waiting for that lock.
    // Returns true once the action completes, false if it was skipped, and propagates its failure.
    internal bool TryRunMaintenanceStep(Action<DatabaseParts> step) => TryRunMaintenanceStep(step, automatic: false);

    private bool TryRunMaintenanceStep(Action<DatabaseParts> step, bool automatic)
    {
        if (!_barrier.TryEnter(out var scope))
        {
            return false;
        }

        using (scope)
        {
            if (_lifecycle.Read().State != LatticeDatabaseStateEnum.Ready)
            {
                return false;
            }

            _testInputs?.BeforeMaintenanceWrites?.Invoke();

            if (!_writes.TryEnter())
            {
                return false;
            }

            DatabaseParts? parts = null;
            Action? notify = null;
            try
            {
                // Again under the lock of the writes, under which a fault is marked on both roles, and without which no
                // load is freed: the parts of a Ready instance stand until this step is over.
                if (_lifecycle.Read().State != LatticeDatabaseStateEnum.Ready)
                {
                    return false;
                }

                parts = Part(_instance).Parts!;
                step(parts);

                return true;
            }
            catch when (automatic && parts is not null)
            {
                // Even a turn that never moved a block can have changed text storage
                // or freed part of a root. No later holder can resume its work.
                notify = parts.Coordinator.FaultMaintenance();
                throw;
            }
            finally
            {
                _writes.Exit();
                notify?.Invoke();
            }
        }
    }

    // Steps 6 to 11 of the close (CloseAsync), once the operations in progress have ended. When nothing
    // is in progress it runs to its end before it returns. The wait for the reads runs on a thread of the
    // pool, because a read may be held by a test while its caller goes on; it ends as
    // ReadEpochs.WaitForReadsBefore says. What needs the lock of the writes runs there too while another thread holds it. A
    // step that fails does not keep the next from running, and the close reports the first failure once everything is freed.
    private async Task FreeAfterOperationsAsync(Task operationsEnded, long mark, TaskCompletionSource closed)
    {
        await operationsEnded.ConfigureAwait(false);

        ChildListener? listener;
        MasterLink? master;
        Task? loaded;
        Task? following;
        Task? maintaining;
        Task? checkpointing;
        Persistence.Checkpoint? checkpoint;
        Task? watching;
        DurableStore? store;

        lock (_stateLock)
        {
            listener = _listener;
            loaded = _loaded?.Task;
            maintaining = _maintaining;
            checkpointing = _checkpointing;
            checkpoint = _checkpoint;
            watching = _watching;
            store = _store;
        }

        try
        {
            if (maintaining is not null)
            {
                await maintaining.ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        // The checkpoint reads the arena and calls the session: it ends before either is let go. The
        // worker finishes the checkpoint in progress.
        try
        {
            if (checkpointing is not null)
            {
                await checkpointing.ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        // So does the master's own work on the store, which calls the session under its turn, and a call in a turn
        // whose caller stopped waiting (WriteCoordinator.InTurnAsync).
        try
        {
            if (watching is not null)
            {
                await watching.ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        // With no write left, the close saves what the base is still missing. A store that had ended has just left a call
        // without an answer: a save would cost the close another attempt, and the journal keeps what the base misses. No save
        // either when the store could not be ended.
        try
        {
            if (store is not null && await store.EndAsync().ConfigureAwait(false) && checkpointing is not null)
            {
                await checkpoint!.SaveAtCloseAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        try
        {
            if (listener is not null)
            {
                await listener.StopAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        try
        {
            if (loaded is not null)
            {
                await loaded.ConfigureAwait(false);
            }

            // The follower is set before the open ends, so it is known once the open has ended; the close
            // ended its waits when it began, and its task ends at once.
            lock (_stateLock)
            {
                master = _master;
                following = _following;
            }

            if (following is not null)
            {
                await following.ConfigureAwait(false);
            }

            master?.Dispose();
            master?.ReleaseBacking();
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        try
        {
            // The parts are set only when the open, or a later load, published them; one that the close
            // overtook frees its own arena (Build, LoadAgainAsync). The arena is the only native memory of
            // the database; everything else is managed.
            if (_instance is { Parts: { } parts })
            {
                if (parts.Epochs.HasReadsBefore(mark))
                {
                    _testInputs?.BeforeCloseReadWait?.Invoke();
                    await Task.Run(() => parts.Epochs.WaitForReadsBefore(mark, givesUp: null, CancellationToken.None)).ConfigureAwait(false);
                }

                // The barrier has drained every counted operation, the network has stopped, and the
                // reads have left. Only a recovery that its open gave up can still come to this lock. While it
                // holds it, the caller of the close does not wait.
                if (_writes.TryEnter())
                {
                    try
                    {
                        KeepFailure(FreeLoad(parts));
                    }
                    finally
                    {
                        _writes.Exit();
                    }
                }
                else
                {
                    await Task.Run(() =>
                    {
                        lock (_writes)
                        {
                            KeepFailure(FreeLoad(parts));
                        }
                    }).ConfigureAwait(false);
                }
            }
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        ILatticePersistenceSession? session;
        Task? releasing;
        lock (_stateLock)
        {
            session = _persistenceSession;
            _persistenceSession = null;
            releasing = _releasing;
        }

        try
        {
            if (releasing is not null)
            {
                await releasing.ConfigureAwait(false);
            }
            else if (session is not null)
            {
                await ReleaseLeadershipAsync(session).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            KeepFailure(exception);
        }

        // Nothing uses the parts any more: every member reaches them only once it has found the state
        // Ready, through the barrier, which admits nothing now, or through Part. So an instance kept
        // alive after its close holds none of them, nor its network.
        lock (_stateLock)
        {
            _instance = null;
            _listener = null;
            _master = null;
            _followingLoop = null;
            _following = null;
            _maintaining = null;
            _checkpointing = null;
            _checkpoint = null;
            _watching = null;
            _store = null;
            _releasing = null;
        }

        RunSteps(
            // An attempt to come back can have attached its connection after the locks were stopped.
            static database => database._locks.Attach(null),
            static database => database._budget.Close());

        if (_failure is { } failure)
        {
            closed.SetException(failure);
        }
        else
        {
            closed.SetResult();
        }
    }

    // Under the lock of the writes, once no read and no write can reach the load: frees all of it, whatever
    // fails on the way, and returns the first failure. The last drain frees what is retired, and with the
    // roots it frees go their references to text entries (Storage.Text.TextTable): a change of a count, which
    // runs only on the thread that holds this lock.
    private Exception? FreeLoad(DatabaseParts parts)
    {
        Exception? failure = null;

        // Once the reads have left, a failure in one retirement step cannot keep the arena alive.
        try
        {
            if (_lifecycle.Read().RetirementUncertain)
            {
                // Drop managed arrays, but never follow a suspect cursor into native memory.
                parts.Arena.Budget.ReleaseAllAfterReads();
            }
            else
            {
                parts.Retired.DrainAtClose(_testInputs?.BeforeCloseRetiredTrim);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        try
        {
            parts.Retired.Clear();
        }
        catch (Exception exception)
        {
            failure ??= exception;
        }

        parts.Coordinator.ClearReceipts();

        // The application can hold a set, or a search it has begun, for as long as it likes.
        foreach (var table in parts.Tables.InSchemaOrder)
        {
            table.LetGo();
        }

        parts.Arena.Dispose();
        EndBudgetOf(parts.Arena.Budget);

        return failure;
    }

    // The open of a master, one operation inside the barrier of the close. A failed open completes once the
    // close it began has completed, so that the instance leaves nothing behind when the call fails.
    private async ValueTask OpenMasterAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!_barrier.TryEnter(out var scope))
            {
                throw new OperationCanceledException(_closing.Token);
            }

            using (scope)
            {
                if (_options.PersistenceProvider is { } provider)
                {
                    await AcquireMasterAsync(provider, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await StartMemoryOnlyAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            try
            {
                await CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // Shared close reports its own failure to close waiters. The open must
                // preserve the earlier failure that prevented startup.
            }

            throw;
        }
    }

    private async ValueTask StartMemoryOnlyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var addresses = await ResolveWithinOpenTimeoutAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var parts = Build(_options.Schema!, DurableCatalog.NewHistory(), LeadershipLine.Empty, child: false).Parts!;
            StartListener(parts, databaseId: null, addresses);

            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_lifecycle.Read().IsClosed, this);
                BecomeReady();
            }
        }
        catch (ObjectDisposedException) when (IsClosed)
        {
            throw new OperationCanceledException(_closing.Token);
        }
    }

    // For a MemoryOnly master, whose open waits for nothing but this lookup. The open of a Durable master has
    // one deadline for all its steps (AcquireMasterAsync).
    private async ValueTask<IPAddress[]?> ResolveWithinOpenTimeoutAsync(CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(_options.OpenTimeout, DeliveryTime);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token, deadline.Token);

        return await ResolveListenerAsync(opening.Token, cancellationToken).ConfigureAwait(false);
    }

    // The addresses the host of ListenUri names, each once: the address itself, at once, or those the system
    // resolves a name to, at least one. Null without a ListenUri. The first token ends with the open: its deadline,
    // the close and the token of the caller, which is the second.
    private async ValueTask<IPAddress[]?> ResolveListenerAsync(CancellationToken opening, CancellationToken cancellationToken)
    {
        if (_options.ListenUri is not { } listenUri)
        {
            return null;
        }

        var host = listenUri.DnsSafeHost;
        if (IPAddress.TryParse(host, out var address))
        {
            return [address];
        }

        try
        {
            var resolve = _testInputs?.ResolveListenHostAsync ?? Dns.GetHostAddressesAsync;
            var addresses = await resolve(host, opening).WaitOrLeaveAsync(opening).ConfigureAwait(false);

            return addresses.Length > 0 ? [.. addresses.Distinct()] : throw new SocketException((int)SocketError.HostNotFound);
        }
        catch (SocketException exception)
        {
            throw new LatticeException(LatticeErrorEnum.InvalidConfiguration,
                $"The master cannot listen at {listenUri}: {exception.Message}", exception);
        }
        catch (OperationCanceledException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsClosed)
            {
                throw new OperationCanceledException(_closing.Token);
            }

            throw new LatticeException(LatticeErrorEnum.Unavailable,
                $"The host {listenUri.Host} at which the master listens was not resolved within {_options.OpenTimeout}.", exception);
        }
    }

    // How often this node asks its peer for a sign of life: a third of the timeout, so that a late one does not end it.
    private int HeartbeatIntervalMilliseconds => (int)(_options.PeerSilenceTimeoutInForce.Ticks / (3 * TimeSpan.TicksPerMillisecond));

    // Inside the close barrier, so shutdown finds the listener even if it races startup.
    // A MemoryOnly master needs a new identity only if it accepts children.
    private void StartListener(DatabaseParts parts, Guid? databaseId, IPAddress[]? addresses)
    {
        var schema = parts.Schema;
        var history = parts.Clock.History;

        if (_options.ListenUri is { } listenUri)
        {
            var hello = HelloCheck.Of(databaseId ?? Guid.NewGuid(), history, schema.Fingerprint, LatticeRoleEnum.Master, HeartbeatIntervalMilliseconds, _options.DatabaseName!,
                parts.Clock.Leaderships);
            var capture = new Capture(parts.Arena, parts.Roots, parts.Epochs, parts.Clock, parts.Writes, parts.Delivery, parts.Tables, hello, SchemaTransfer.Saved(schema));
            var forwarded = new ForwardedWrites(parts.Coordinator, _lifecycle, parts.Tables, parts.Arena, _locks, parts.Clock);
            var listener = ChildListener.Start(listenUri, addresses!, capture, forwarded, _options.OpenTimeout, _options.ConcurrentChildLoadLimit,
                _options.PeerSilenceTimeoutInForce, _testInputs);

            lock (_stateLock)
            {
                _listener = listener;
            }

            // A child can write here already: a fault that came before the listener was set has left its end to this look.
            if (_lifecycle.Read().IsFaulted)
            {
                EndChildren();
            }
        }

        _testInputs?.BeforeMasterReady?.Invoke();
    }

    // The open of a child (LoadFromMasterAsync). Every failure, a timeout and a cancellation close the
    // instance, and the call completes once the close has completed: no connection, no task and no memory
    // of the open is left.
    private async Task OpenChildAsync(CancellationToken cancellationToken)
    {
        try
        {
            await LoadFromMasterAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Decided before the close of the failed open, which would look like one the application asked for.
            var failure = ChildLoad.OpenFailure(exception, cancellationToken, IsClosed, _options.MasterUri, _options.OpenTimeout);

            await CloseAsync(CancellationToken.None).ConfigureAwait(false);

            if (ReferenceEquals(failure, exception))
            {
                throw;
            }

            throw failure;
        }
    }

    // Connects to the master (Child.MasterConnector), loads its database (LoadAsync) and is Ready. From then on the child
    // follows its master and comes back to it after every loss (Child.Following.FollowingLoop), until it closes or is faulted.
    // The task ends when the open has ended, whatever ended it, and only then: the close waits for it (_loaded).
    private async Task LoadFromMasterAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            var token = opening.Token;

            // A child holds nothing before it loads: an empty identity, history zero, an empty
            // fingerprint; it names the database it was given (Replication.HelloBody).
            var hello = HelloCheck.Of(Guid.Empty, 0, default, LatticeRoleEnum.Child, HeartbeatIntervalMilliseconds, _options.DatabaseName!, LeadershipLine.Empty) with { Instance = _number };
            var connector = new MasterConnector(_options, _budget, _testInputs);
            var master = await connector.OpenAsync(hello, token).ConfigureAwait(false);

            lock (_stateLock)
            {
                if (_lifecycle.Read().IsClosed)
                {
                    master.Dispose();
                    master.ReleaseBacking();
                    throw new ObjectDisposedException(GetType().FullName);
                }

                _master = master;
                _lifecycle.Enter(LatticeDatabaseStateEnum.Loading);
            }

            var first = await master.ReceiveFirstAsync(token).ConfigureAwait(false);
            var (schema, counts) = await ChildLoad.ReceiveSchemaAsync(master, first, _budget.Limit, token).ConfigureAwait(false);
            var instance = Build(schema, master.Master.History, master.Master.Leaderships, child: true);
            var following = new FollowingLoop(this, instance, connector, hello, _locks, _lifecycle, _budget, _options, _testInputs);
            await LoadAsync(following, instance.Parts!, master, counts, (follower, catchUp) => ServeFirstLoad(following, follower, catchUp), token).ConfigureAwait(false);
        }
        finally
        {
            _loaded!.SetResult();
        }
    }

    // The first load becomes the database of the instance, and the child follows its master from now on. A close that came
    // meanwhile wins.
    private void ServeFirstLoad(FollowingLoop following, Follower follower, CatchUpReport catchUp)
    {
        lock (_stateLock)
        {
            if (_lifecycle.Read().IsClosed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            CatchUp = catchUp;
            _master = null;
            following.Follow(follower);
            _followingLoop = following;
            _following = InstanceWorker.Start(() => following.RunAsync(_closing.Token));
            BecomeReady();
        }
    }

    // The rest of a load, the first one of the instance or a later one, into its parts: the roots, then the transactions of
    // (S, R] that follow LoadEnd, during which the child is CatchingUp. Serve gets the follower that has applied R and what
    // it applied, and makes the child Ready. Whatever ends the load before that ends the follower first.
    private async Task LoadAsync(FollowingLoop following, DatabaseParts parts, MasterLink master, long[] counts,
        Action<Follower, CatchUpReport> serve, CancellationToken cancellationToken)
    {
        var end = await ChildLoad.ReceiveRootsAsync(master, parts, counts, _budget, cancellationToken).ConfigureAwait(false);
        CheckAgainstLastVisible(parts.Clock, end);

        lock (_stateLock)
        {
            if (_lifecycle.Read().IsClosed)
            {
                throw new ObjectDisposedException(GetType().FullName);
            }

            _lifecycle.Enter(LatticeDatabaseStateEnum.CatchingUp);
        }

        var follower = following.FollowerOf(parts, master, end, _closing.Token);

        try
        {
            serve(follower, await follower.CatchUpAsync(cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            await follower.AbandonAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Under the state lock: publish Ready and register its asynchronous worker before close can
    // take the lock. The worker captures neither the arena nor the writes lock while it waits. One that
    // stopped by a failure of its own does not start again, and the close reports it.
    private void BecomeReady()
    {
        _lifecycle.Enter(LatticeDatabaseStateEnum.Ready);
        if (_testInputs?.DisableBackgroundMaintenance != true && _lifecycle.Read().MaintenanceFailure == LatticeMaintenanceFailureEnum.None)
        {
            _maintaining = InstanceWorker.Start(() => MaintainAsync(_closing.Token));
        }
    }

    private async Task MaintainAsync(CancellationToken cancellationToken)
    {
        try
        {
            // A missed tick can coalesce while a turn runs. Disposing wakes a parked wait on close.
            using var cadence = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
            using var wakeOnClose = cancellationToken.UnsafeRegister(static timer => ((PeriodicTimer)timer!).Dispose(), cadence);
            while (State == LatticeDatabaseStateEnum.Ready)
            {
                _testInputs?.BeforeMaintenanceWait?.Invoke(cancellationToken);
                if (!await cadence.WaitForNextTickAsync().ConfigureAwait(false))
                {
                    break;
                }

                TryRunMaintenanceTurn();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            && _lifecycle.Read().MaintenanceFailure != LatticeMaintenanceFailureEnum.IntegrityUncertain)
        {
        }
        catch
        {
            // A failure inside the mutation was already marked under the lock. A
            // failure outside it only stops this worker. Close observes the task.
            if (_lifecycle.Read().MaintenanceFailure == LatticeMaintenanceFailureEnum.None)
            {
                _lifecycle.StopMaintenance();
            }

            throw;
        }
    }

    // The memory budget is the limit of the arena, the native memory in which the entities are stored, with
    // the blocks that writes in progress prepared there and what writes retired until the reads that could
    // reach it have left: the option, or half of the memory of the process as .NET reports it, read at open,
    // and never less than one segment (docs/decisions/write-admission.md), unless a test gave the options of
    // the arena, which are then the options of the arena and the option is not read. It is fixed at open
    // (EngineCounters.MemoryLimit). A write the arena cannot hold is WriteRejected with Limit Memory, as the
    // write coordinator decides. The indexes, the root entries and what an enumeration remembers are not
    // counted yet. An entity has no size limit of its own (docs/decisions/write-admission.md, "Configurable
    // root-object size limit"); one String or Binary value above 268,173,376 bytes, the capacity of one
    // directory block of chunks, is ValidationFailed with the field named, a fixed rule of the storage
    // format, which the validation of the core checks before a write reaches the engine.
    private long MemoryLimitInForce() =>
        _testInputs?.Arena?.MemoryLimit
        ?? _options.MemoryLimit
        ?? Math.Max(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2, LatticeDatabaseOptions.ArenaSegmentSize);

    // Builds an empty database of the schema in the history and the leaderships given, the parts of its load
    // first and then those that live as long as the instance, publishes them as one and returns them; the caller
    // makes the instance Ready. A close that came meanwhile wins: what was built is freed, and the open fails
    // with ObjectDisposedException.
    private OpenInstance Build(LatticeSchema schema, ulong history, LeadershipLine leaderships, bool child, DatabaseLayout? prepared = null)
    {
        var parts = BuildLoad(schema, ClockOf(history, leaderships, child), child, prepared);

        try
        {
            var instance = BuildInstance(parts, child);

            lock (_stateLock)
            {
                if (_lifecycle.Read().IsClosed)
                {
                    throw new ObjectDisposedException(GetType().FullName);
                }

                _instance = instance;
            }

            return instance;
        }
        catch
        {
            // Nothing was published; the arena has no segment yet, so this frees nothing that a reader
            // could reach.
            parts.Arena.Dispose();
            EndBudgetOf(parts.Arena.Budget);
            throw;
        }
    }

    // The clock of a load that has published nothing.
    private PositionClock ClockOf(ulong history, LeadershipLine leaderships, bool child) =>
        new(history, _lifecycle, _testInputs?.PositionWaitTime) { Leaderships = leaderships, Follows = child };

    // The parts of a load that holds nothing yet, with its clock. The coordinator of a child admits no write but
    // shares the fault path of an automatic turn; application takes the lock of the writes itself
    // (Child.Loading.ReceivedChanges).
    private DatabaseParts BuildLoad(LatticeSchema schema, PositionClock clock, bool child, DatabaseLayout? prepared)
    {
        var arenaOptions = _testInputs?.Arena ?? new ArenaOptions { MemoryLimit = _budget.Limit };

        // A child has a budget for each load, whose end gives all of it back. A master has one load as long as it is open, and
        // charges the budget of the instance itself.
        var budget = child ? _budget.ForLoad() : _budget;
        Arena? arena = null;

        try
        {
            // The small fixed bookkeeping, reserved once, before anything is made for it: on a master that of the instance
            // too, with its reserve for one delete; on a child that of the load alone (BuildInstance). The leaderships are
            // the one part whose size neither the schema nor the options say.
            budget.ReserveHeadroom((child ? Headroom.OfLoad(schema) : Headroom.For(schema, _options)) + clock.Leaderships.Bytes,
                child ? 0 : Headroom.DeleteReserveBytes(schema));
            arena = new Arena(arenaOptions, _testInputs?.Allocator ?? new NativeAllocator(), _seed, _writes,
                _testInputs?.MaintenanceTimeProvider, budget);

            // The journal of a Durable master, the one with a provider, numbers the lifetimes of its roots; a
            // MemoryOnly master and a child count them as they take their entries.
            var roots = new RootTable(
                budget, _testInputs?.RootPageLimit, countsLifetimes: _options.PersistenceProvider is null);
            var epochs = new ReadEpochs(_lifecycle);
            var retired = new RetiredMemory(epochs, arena, roots, _testInputs?.BeforePublishedRetiredTrim)
            {
                BeforeRetirement = _testInputs?.BeforeRetirement,
                AfterMaintenanceMutation = _testInputs?.AfterMaintenanceMutation,
            };
            var delivery = !child && _options.ListenUri is not null
                ? new DeliveryTail(_options.PendingDeliveryByteLimit ?? Math.Min(DeliveryTail.DefaultCeiling, _budget.Limit / 5),
                    _options.SlowPeerTimeout, _writes, DeliveryTime)
                {
                    BeforeSignal = _testInputs?.BeforeSendersWake,
                }
                : new DeliveryTail();
            var views = new ResidentViews(arena, schema.StringEncoding);
            var tables = new EntityTables([.. schema.EntityTypes.Select(entityType =>
                EntityTable.Open(entityType, schema, arena, roots, epochs, retired, clock, views, _seed, prepared))]);
            var changes = new ChangePublisher(arena, roots, retired, clock, tables);

            if (!child)
            {
                Headroom.HoldDeleteNodeBlocks(arena, tables);
            }

            var executor = new WriteExecutor(arena, roots, retired, clock, changes, delivery,
                child ? null : new BlockImport(arena, descriptors: tables.MostDescriptors));
            var coordinator = new WriteCoordinator(
                _writes,
                executor,
                changes,
                retired,
                epochs,
                delivery,
                _testInputs?.Persistence,
                _barrier,
                clock,
                schema.Fingerprint,
                _options,
                _testInputs?.OperationTime ?? TimeProvider.System,
                _testInputs?.BeforeForwardedReply,
                _locks.ObserveUncertain,
                Fault,
                KeepFailure)
            {
                BeforeToldRefusal = _testInputs?.BeforeToldRefusal,
                BeforeToldAnswer = _testInputs?.BeforeToldAnswer,
            };
            var received = child
                ? new ReceivedChanges(arena, roots, retired, clock, epochs, tables, changes, _writes, _barrier, Fault,
                    _testInputs?.BeforeReceivedRootListGrowth, beforePreparationMember: _testInputs?.BeforeChildPreparationMember)
                : null;

            return new DatabaseParts
            {
                Schema = schema,
                Arena = arena,
                Roots = roots,
                Retired = retired,
                Clock = clock,
                Epochs = epochs,
                Writes = _writes,
                Coordinator = coordinator,
                Publisher = changes,
                Delivery = delivery,
                Tables = tables,
                Maintenance = new AutomaticMaintenance(
                    _testInputs?.BeforeTextMigrationPageAllocation, _testInputs?.BeforeRootReclamationAllocation),
                Received = received,
            };
        }
        catch
        {
            arena?.Dispose();
            EndBudgetOf(budget);
            throw;
        }
    }

    // Once nothing charges the budget of a load any more: what no structure of the load gave back itself. The budget of the
    // instance, which a master charges, ends with the instance (FreeAfterOperationsAsync).
    private void EndBudgetOf(MemoryBudget load)
    {
        if (load != _budget)
        {
            load.Close();
        }
    }

    // What lives as long as the instance and reaches the parts of its load: the sets, and on a child the
    // forwarder, through which its writes go to its master (Sets.SetOperations) by the sender of its connection
    // (Child.Following.Follower), with the bookkeeping and the reserve for one delete that stay over its loads.
    private OpenInstance BuildInstance(DatabaseParts parts, bool child)
    {
        if (child)
        {
            _budget.ReserveHeadroom(Headroom.OfChild, Headroom.ChildDeleteReserveBytes);
        }

        var forwarder = child
            ? new Forwarder(parts.Clock, _lifecycle, _options.SynchronizationTimeout, _options.SlowPeerTimeout, _budget, _testInputs,
                () => _followingLoop?.AttemptFailure)
            : null;
        var reads = new ReadSettings(_options, _testInputs?.ReadTimestamps);
        var operations = new Dictionary<LatticeEntityType, SetOperations>();
        var recordSets = new Dictionary<LatticeEntityType, RecordSet>();

        foreach (var table in parts.Tables.InSchemaOrder)
        {
            var forType = new SetOperations(this, table, child ? null : parts.Coordinator, forwarder, reads, _reloads);

            operations.Add(table.EntityType, forType);
            recordSets.Add(table.EntityType, new RecordSet(forType));
        }

        return new OpenInstance(parts)
        {
            Forwarder = forwarder,
            Operations = operations,
            RecordSets = recordSets,
        };
    }

    // A publication, a storage mutation, the maintenance or the master's own work failed
    // (docs/design/write-path.md, "A fault"): the rest of the fault, after the lock of the writes under which
    // the mark was set in the lifecycle, on a master by the write coordinator and on a child by ReceivedChanges.
    // Writes, reads and State saw the mark at once; State shows Closed over it. Here, where the close waits for it,
    // the switch of the tests runs on a master (a child offers it under the lock of the writes,
    // Entities.ChangePublisher.OfferFaultSwitch), a Durable master begins to release its store
    // (ReleaseAfterFault), the waits for a position are woken, and a master begins to end the connections of its children
    // (EndChildren). It waits for none of them. Every step runs whatever became of the one before, because the outcomes of
    // the writes come behind them all. The writes in progress end as the write coordinator says, and a close
    // works. A MemoryOnly instance that faulted has lost its data.
    private void Fault()
    {
        RunSteps(
            static database => database._testInputs?.BeforeFaultNotification?.Invoke(),
            static database => database._locks.Stop(),
            static database => database._reloads.End());

        if (_options.Role == LatticeRoleEnum.Master)
        {
            RunSteps(
                static database => database._instance?.Parts?.Publisher.OfferFaultSwitch(),
                static database => database.ReleaseAfterFault());
        }

        // A child that loads again can have no parts, and a close beside a call in a turn can have let go of the instance.
        RunSteps(
            static database => database._instance?.Clock.WakeAll(),
            static database => database._instance?.Parts?.Coordinator.WakeAdmissions(),
            static database => database.EndChildren());

        if (_lifecycle.Read().RetirementUncertain && _followingLoop is not null)
        {
            RunSteps(
                static database => database._followingLoop?.Current?.EndRequests(),
                static database => database._closing.Cancel());
        }
    }

    // After a fault of a master with a listener: its children hear of it as of a close, or lose their connections at once when
    // the master cannot say which memory is in use. The close joins this work, and begins it when it could not begin here.
    private void EndChildren()
    {
        ChildListener? listener;
        lock (_stateLock)
        {
            listener = _listener;
        }

        _ = listener?.StopAsync(abort: _lifecycle.Read().RetirementUncertain);
    }

    // 64 bits from the random source of the system (RandomNumberGenerator).
    private static ulong DrawSeed()
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];

        RandomNumberGenerator.Fill(bytes);

        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    private static ClassSet<TEntity> ClassSetOf<TEntity>(OpenInstance instance)
        where TEntity : class
    {
        var binding = EntityBinding<TEntity>.For(instance.Schema);

        return new ClassSet<TEntity>(instance.Operations[binding.EntityType], binding);
    }

    // Closed is set before the position clock wakes the waiters.
    internal bool IsClosed => _lifecycle.Read().IsClosed;

    // ObjectDisposedException after the close, Unavailable once Faulted or before Ready.
    internal void ThrowIfNotReady() => _lifecycle.Read().ThrowIfNotReady();

    // The same for a member that needs the database and none of its data, which a child that loads again has too.
    internal void ThrowIfNotOpen() => _lifecycle.Read().ThrowIfNotOpen();

    // The parts of a Ready instance, for a member that reads its data.
    private DatabaseParts ReadyParts()
    {
        while (true)
        {
            if (ServedParts() is { } parts)
            {
                return parts;
            }

            ThrowIfNotReady();
        }
    }

    // The parts of the load the instance serves, null while a child loads again. They are the same before and after the look
    // at the state: a child can begin to load again at any moment, and its next load is there before it is served.
    private DatabaseParts? ServedParts()
    {
        while (true)
        {
            var parts = _instance?.Parts;
            var state = _lifecycle.Read();
            state.ThrowIfNotOpen();

            if (state.IsReloading)
            {
                return null;
            }

            if (parts is not null && parts == _instance?.Parts)
            {
                return parts;
            }
        }
    }

    // After ThrowIfNotReady, for a member that reaches the parts of the open database or its network: the
    // part, read once, which is null only once the close has let go of it, and the state was Closed before
    // that (FreeAfterOperationsAsync). So a member that read the state Ready just before a close that then
    // ran to its end reports ObjectDisposedException as every member after the close does; inside the
    // barrier of the close it is never null.
    private T Part<T>(T? part)
        where T : class
    {
        ObjectDisposedException.ThrowIf(part is null, this);

        return part;
    }
}
