using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication.Updates;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// A master admits writes, prepares them in entity order and publishes each committed group in order.
// The coordinator dispatches ready work before unlocking unless a group is in flight.
// The lock protects admission order, queues, the group, MemoryRefusal, receipts and the mutable
// storage used by the executor. A child admits no writes here.
//
// Publication can take the position clock or a delivery cursor's gate inside the write lock, never
// the reverse. Persistence only takes the group under the lock. All I/O, waits, caller callbacks
// and caller notifications run outside it. A fault is marked before releasing the lock.
// The lock transfers pending writes between threads. ChangePublisher uses release stores
// to make published data visible to readers, who never take the write lock.
//
// A call that completes in its first hold can reuse its pending record. Otherwise the record owns
// the close barrier scope through delivery of the outcome. Cancellation can withdraw a write up to
// dispatch. See docs/design/write-path.md, "Inside the coordinator".
internal sealed partial class WriteCoordinator
{
    // One hold of the write lock. Local to the thread making the decisions, passed by reference.
    // Only a maintenance fault hands the whole notification to the caller releasing the lock.
    private struct Hold
    {
        // Execute or MemoryRefusal.Resolve names the submitting call's write. MarkCompleted
        // sets OwnEnded so that call returns its own outcome instead of completing a task.
        public PendingWrite? Own;

        public bool OwnEnded;

        // MemoryRefusal.BeginWaitForReads picks one owner of the last try. Execute passes
        // ResolveHere to WaitForOutcome. CarryOutDecisions queues MemoryRefusal when scheduled.
        public bool ResolveHere;

        public bool ScheduleResolution;

        public bool StartDurable;

        // MemoryRefusal offers the first wait to the test switch. CarryOutDecisions runs it.
        public PendingWrite? WaitSwitch;

        // PublishGroup requests a position wake after publication and a child wake after
        // an append to the delivery tail. CarryOutDecisions wakes each after unlocking.
        public bool Published;

        public bool Delivered;

        // FaultMaintenance, FaultPreparation or FaultGroup marks the fault under the lock.
        // CarryOutDecisions finishes notifying the database after unlocking.
        public bool Faulted;

        // AdvanceChain, ReleaseWaitersOf, RejectUndispatched and MemoryRefusal release waiters
        // in FIFO order. StartReadyAndCommit drains them before unlocking. Until Start, each
        // keeps its previous state but has left its queue or chain, hidden from Withdraw.
        private WriteQueue _ready;

        // MarkCompleted links the other calls here. CarryOutDecisions delivers each outcome once.
        public PendingWrite? Ended;

        public readonly bool HasReady => !_ready.IsEmpty;

        public void AddReady(PendingWrite write) => _ready.Append(write);

        public PendingWrite? TakeReady() => _ready.TakeFirst();

        public void AddEnded(PendingWrite write)
        {
            write.NextEnded = Ended;
            Ended = write;
        }
    }

    public static readonly TimeSpan GenerationDuration = TimeSpan.FromMinutes(1);

    private readonly OperationReceipts? _receipts;
    private readonly TimeProvider _operationTime;
    private readonly Action<LatticeOperationId>? _capture;

    // The lock of the writes (see the class).
    private readonly Lock _writes;

    private readonly WriteExecutor _executor;

    // Gives back what a prepared write that is not published took and reserved.
    private readonly ChangePublisher _changes;

    private readonly MemoryRefusal _memory;

    // The one wait for the reads of the pieces that wait in the line of memory (FreeRetired): the epochs asked for
    // and not served yet, the pieces that wait, and what cancels the wait, null while none runs. Under the lock of
    // the writes.
    private readonly SortedSet<long> _readsEpochs = [];
    private int _piecesWaiting;
    private CancellationTokenSource? _readsWait;

    // The budget of the instance, which the estimates of ordinary writes are reserved in.
    private readonly MemoryBudget _budget;

    // The lifecycle of the instance (the one of the protection of reads), which decides a write by the
    // precedence of docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance".
    private readonly InstanceLifecycle _lifecycle;

    // The tail of the transactions for the children, whose senders are woken after a hold that appended.
    private readonly DeliveryTail _delivery;

    private readonly IPersistence? _persistence;
    private readonly TimeSpan _admissionTimeout;
    private readonly Action<Task> _uncertainJoin;

    private readonly CloseBarrier _barrier;

    private readonly PositionClock _clock;

    // How long a write waits for the position of its session when the session does not say.
    private readonly TimeSpan _synchronizationTimeout;

    // The rest of a fault whose mark a hold set (EngineDatabase.Fault): the switch of the tests and the
    // wake of the waits for a position.
    private readonly Action _faultDatabase;

    // The group handed to the persistence step, formed anew for every dispatch.
    private readonly CommitGroup _group;

    // The writes prepared and not handed to the persistence step yet, in the order they were prepared.
    private WriteQueue _prepared;

    // Whether the group holds writes, which are prepared and not published: from the first write
    // FormGroup takes into it, through the persistence step, until it is published or the database faults.
    private bool _groupPending;

    // The writes admitted and not completed that waited, the waiters, in the order of their admission
    // (docs/design/write-path.md, "The refusal").
    private PendingWrite? _oldestWaiter;

    private PendingWrite? _newestWaiter;

    private readonly WaitingEntities _waitingEntities;

    // The number of the last write admitted.
    private long _admitted;

    // The counters (EngineCounters), written under the lock and read by the counters of the database.
    private int _queued;

    private int _largestGroup;

    private long _largestGroupBytes;

    // The record for the next write (docs/design/write-path.md, "What a write allocates"); null when none is kept.
    private PendingWrite? _spare;

    // The coordinator of a master. A child has one as well, which admits no write: its writes are
    // forwarded to its master (Child.Forwarding.Forwarder).
    public WriteCoordinator(
        Lock writes,
        WriteExecutor executor,
        ChangePublisher changes,
        RetiredMemory retired,
        ReadEpochs epochs,
        DeliveryTail delivery,
        IPersistence? persistence,
        CloseBarrier barrier,
        PositionClock clock,
        LatticeFingerprint schemaFingerprint,
        LatticeDatabaseOptions options,
        TimeProvider operationTime,
        Action<Task> uncertainJoin,
        Action faultDatabase)
    {
        _writes = writes;
        _executor = executor;
        _group = new CommitGroup();
        _changes = changes;
        _memory = new MemoryRefusal(this, retired, epochs);
        _budget = retired.Budget;
        _waitingEntities = new WaitingEntities(_budget);
        _lifecycle = epochs.Lifecycle;
        _delivery = delivery;
        var durable = options.PersistenceMode == LatticePersistenceModeEnum.Durable;
        _persistence = persistence ?? (durable ? null : new MemoryOnlyPersistence());
        _admissionTimeout = options.OperationAdmissionTimeout;
        _barrier = barrier;
        _clock = clock;
        _synchronizationTimeout = options.SynchronizationTimeout;
        SchemaFingerprint = schemaFingerprint;
        _capture = options.OperationSubmitting;
        _operationTime = operationTime;
        _uncertainJoin = uncertainJoin;
        if (options.Role == LatticeRoleEnum.Master && !durable)
        {
            _receipts = new OperationReceipts(writes, _lifecycle, _budget, clock.History, operationTime, options);
        }

        _faultDatabase = faultDatabase;
    }

    public LatticeFingerprint SchemaFingerprint { get; }

    // The clock of admissions and of the deadlines of forwarded writes.
    public TimeProvider OperationTime => _operationTime;

    public long Generation => _store?.Generation ?? _receipts!.Generation;

    public void MaintainReceipts() => _receipts?.Maintain();

    public void ChangeRetention(TimeSpan retention) => _receipts!.ChangeRetention(retention);

    public void WakeAdmissions()
    {
        _receipts?.Wake();
        _store?.Admissions.Stop();
    }

    public void ClearReceipts()
    {
        _receipts?.Clear();
    }

    // The writes admitted and not completed (EngineCounters.QueuedWrites).
    public int QueuedWrites => Volatile.Read(ref _queued);

    // The most writes, and the most bytes, one group held since the open, each taken by itself.
    public int LargestCommitGroup => Volatile.Read(ref _largestGroup);

    public long LargestCommitGroupBytes => Volatile.Read(ref _largestGroupBytes);

    // Submits a write and returns its task, with its position and whether it changed the database. The
    // values are those of a complete entity for an insert, a replace and an upsert, and null for a
    // delete. The token cancels the write while it waits for its session's position and until its
    // dispatch (see the class). Refusals in the task include ObjectDisposedException after the close.
    // For the session, HistoryMismatch,
    // SynchronizationTimeout and Unavailable; Unavailable after a fault; RevisionConflict, DuplicateKey
    // and NotFound for its condition; WriteRejected, with Limit Memory, for an entity the memory budget
    // cannot hold; IndeterminateOutcome when a publication failed after the persistence step took it.
    // ValidationFailed for text that is not well-formed or a value above the bound of one value comes
    // from the guard of the root writer, only for values that the validation of the core did not check.
    public ValueTask<LatticeWriteResult> SubmitAsync(
        EntityTable table,
        WriteKindEnum kind,
        EntityKey key,
        object?[]? values,
        LatticeRevision? expectedRevision,
        byte[]? keyWidths,
        LatticeSession? session,
        CancellationToken cancellationToken) =>
        SubmitLocal(new WriteSubmission(table, kind, key, values, expectedRevision, KeyWidths: keyWidths), session, cancellationToken);

    public ValueTask<LatticeWriteResult> SubmitUpdateAsync(EntityTable table, EntityKey key, UpdateInput update,
        LatticeRevision? expectedRevision, byte[]? keyWidths, LatticeSession? session, CancellationToken cancellationToken) =>
        SubmitLocal(new WriteSubmission(table, WriteKindEnum.Update, key, ExpectedRevision: expectedRevision, Update: update, KeyWidths: keyWidths),
            session, cancellationToken);

    private ValueTask<LatticeWriteResult> SubmitLocal(in WriteSubmission submission, LatticeSession? session,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<LatticeWriteResult>(cancellationToken);
        }

        if (!TryEnter(session, cancellationToken, out var scope, out var waited, out var refusal))
        {
            return ValueTask.FromException<LatticeWriteResult>(refusal);
        }

        // On a master the position of a session is published already, unless a caller made it up.
        if (!waited.IsCompletedSuccessfully)
        {
            return AdmitAfterAsync(waited, scope, submission, session, cancellationToken);
        }

        return Admit(submission, session, scope, cancellationToken);
    }

    // Submits a write batch and returns its task, with its position and whether a member changed the database:
    // its members, in their order (BatchMember), are executed as one write, at one position, or none of them
    // (docs/design/write-path.md, "A write batch"). The refusals of SubmitAsync, in the task: for the batch as
    // a whole, WriteRejected with Limit Memory for a batch the memory budget cannot hold; for a member, its
    // refusal with the place of the member in LatticeException.OperationIndex. ArgumentException at the call
    // when two members are of one entity, which the batch of the core never submits.
    public ValueTask<LatticeWriteResult> SubmitBatchAsync(BatchMember[] members, LatticeSession? session, CancellationToken cancellationToken)
    {
        var keys = new BatchEntities(members.Length);

        foreach (ref readonly var member in members.AsSpan())
        {
            if (!keys.Add((member.Table, member.Key)))
            {
                throw new ArgumentException($"The batch has two members for {member.Table.EntityType.Name} '{member.Key}'.", nameof(members));
            }
        }

        return SubmitLocal(new WriteSubmission(Members: members, Keys: keys), session, cancellationToken);
    }

    // Submits a write a child forwarded, of an entity type the engine stores, which brings its root and
    // where it came from instead of values (docs/design/write-path.md, "Forwarded writes"). Its outcome is its reply,
    // with the refusals of SubmitAsync, and is recorded before the write leaves the barrier of the close;
    // nothing is returned, and the task of its admission is not looked at.
    public void Forward(EntityTable table, WriteKindEnum kind, in EntityKey key, ForwardedOrigin forwarded,
        LatticeRevision? expectedRevision, LatticeSession? session, UpdateInput? update = null) =>
        SubmitForwarded(new WriteSubmission(table, kind, key, ExpectedRevision: expectedRevision, Forwarded: forwarded, Update: update), session);

    // Submits a write batch a child forwarded, its members of entity types the engine stores, each with its
    // root, and the set of their entities, which names none twice (Children.RequestReceiver): one write, as a
    // batch of SubmitBatchAsync is (docs/design/write-path.md, "A write batch"), whose outcome is its reply as
    // for one forwarded write, with the refusals of SubmitBatchAsync.
    public void Forward(BatchMember[] members, BatchEntities keys, ForwardedOrigin forwarded, LatticeSession? session) =>
        SubmitForwarded(new WriteSubmission(Members: members, Keys: keys, Forwarded: forwarded), session);

    // For a batch builder whose addition the budget refused: frees what is retired and no read can reach, as a write
    // refused for memory does first (docs/design/write-path.md, "The refusal"). Nothing once the master closes or
    // faults.
    public void FreeRetired() => FreeRetiredNow(readsToWaitFor: false);

    // For a forwarded request whose charge the budget refused once what is retired was freed: whether memory will be
    // released without it, held by reads of retired memory or by writes admitted and not completed, so that it waits
    // for that memory rather than being refused (docs/design/write-path.md, "The refusal").
    public bool ReleasesMemory()
    {
        if (FreeRetiredNow(readsToWaitFor: true) != 0)
        {
            return true;
        }

        lock (_writes)
        {
            return HoldsPreparedMemory() || _oldestWaiter is not null;
        }
    }

    // For a connection whose piece the budget refused, while it waits in the line of memory: frees what is retired now
    // and, by the one wait of the pieces (WaitForReadsOfPieces), what reads hold once they have left; the token ends
    // the wait of this piece. That free wakes the line; a read that leaves frees nothing itself.
    public void FreeRetired(CancellationToken cancellationToken)
    {
        var epoch = FreeRetiredNow(readsToWaitFor: true);

        if (epoch == 0)
        {
            return;
        }

        bool start;
        lock (_writes)
        {
            _readsEpochs.Add(epoch);
            _piecesWaiting++;
            start = _readsWait is null;
            if (start)
            {
                _readsWait = new CancellationTokenSource();
            }
        }

        cancellationToken.UnsafeRegister(static coordinator => ((WriteCoordinator)coordinator!).StopWaitingForReads(), this);
        if (start)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static coordinator => coordinator.WaitForReadsOfPieces(), this, preferLocal: false);
        }
    }

    // On the thread pool: for the oldest epoch asked for first, waits until the reads before it have left, frees what
    // they held and goes on to the next. It ends once none is left, or once no piece waits, which cancels it.
    private void WaitForReadsOfPieces()
    {
        while (true)
        {
            long epoch;
            CancellationToken stop;
            lock (_writes)
            {
                epoch = _readsEpochs.Min;
                stop = _readsWait!.Token;
            }

            try
            {
                _memory.WaitForReads(epoch, stop);
            }
            catch (OperationCanceledException)
            {
                // No piece waits.
            }

            FreeRetiredNow(readsToWaitFor: false);

            lock (_writes)
            {
                if (!stop.IsCancellationRequested)
                {
                    _readsEpochs.Remove(epoch);
                }

                if (_piecesWaiting == 0 || _readsEpochs.Count == 0)
                {
                    _readsEpochs.Clear();
                    _readsWait!.Dispose();
                    _readsWait = null;
                    return;
                }

                // A piece came after the last one had cancelled the wait.
                if (stop.IsCancellationRequested)
                {
                    _readsWait!.Dispose();
                    _readsWait = new CancellationTokenSource();
                }
            }
        }
    }

    // Under no lock, from the token of a piece that no longer waits: the last such piece cancels the wait for reads.
    // Nothing is registered on the token of that wait, so its cancel runs nothing under the lock.
    private void StopWaitingForReads()
    {
        lock (_writes)
        {
            _piecesWaiting--;
            if (_piecesWaiting == 0)
            {
                _readsWait?.Cancel();
            }
        }
    }

    // Inside the barrier of the close and under the lock: frees what is retired and no read can reach, and returns
    // the epoch before which reads still hold retired memory when asked for it, 0 otherwise, when none does or once
    // the master closes or faults.
    private long FreeRetiredNow(bool readsToWaitFor)
    {
        if (!_barrier.TryEnter(out var scope))
        {
            return 0;
        }

        using (scope)
        {
            lock (_writes)
            {
                return _lifecycle.Read().IsFaulted ? 0 : _memory.FreeRetired(readsToWaitFor);
            }
        }
    }

    // A forwarded write or batch enters the barrier of the close and is admitted, once the position of its
    // session is published when it has one; a refusal before its admission is its reply at once.
    private void SubmitForwarded(in WriteSubmission submission, LatticeSession? session)
    {
        if (!TryEnter(session, CancellationToken.None, out var scope, out var waited, out var refusal))
        {
            submission.Forwarded!.Refuse(refusal);

            return;
        }

        if (!waited.IsCompletedSuccessfully)
        {
            _ = ForwardAfterAsync(waited, scope, submission, session);

            return;
        }

        _ = Admit(submission, session, scope, CancellationToken.None);
    }

    // Arms a fault point for the tests of the engine (EngineDatabase.ArmFault).
    public void ArmFault(EngineFaultPointEnum point, int timesToLetThrough)
    {
        lock (_writes)
        {
            _executor.Arm(point, timesToLetThrough);
        }
    }

    // On a thread of the pool, once the token of a write that waits was cancelled (PendingWrite.Execute):
    // a write that waits in a list leaves it, gives back what it prepared, starts the next write of its
    // chain and ends in OperationCanceledException. A write dispatched, one whose resolution waits for
    // reads, which looks at its token itself, and one that has ended are not touched.
    public void Withdraw(PendingWrite write)
    {
        var hold = default(Hold);

        lock (_writes)
        {
            var cancelled = new OperationCanceledException(write.Token);

            switch (write.State)
            {
                case PendingWriteStateEnum.AwaitingAdmission:
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.Chained:
                    // Unchain relinks the chain around the write, so its end starts no write (MarkCompleted).
                    Unchain(write);
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.WaitingForWrite:
                    write.Holder!.Waiters.Remove(write);
                    write.Holder = null;
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.Prepared:
                    _prepared.Remove(write);
                    _changes.Release(write.Prepared!.Changes);
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.Deferred:
                case PendingWriteStateEnum.WaitingForEarlier:
                case PendingWriteStateEnum.WaitingForPreparedWrites:
                    _memory.Withdraw(write, cancelled, ref hold);
                    break;
            }

            StartReadyAndCommit(ref hold);
        }

        CarryOutDecisions(ref hold);
    }

    // A chained write leaves the chain of its entity; the writes behind it wait behind the one before
    // it. A write in the state Chained outside a hold of the lock always has the write before it: only
    // AdvanceChain clears it, and the write it makes ready is started in the same hold
    // (StartReadyAndCommit, Hold), so Withdraw, the only caller, never meets a chained write without
    // one.
    private static void Unchain(PendingWrite write)
    {
        var earlier = write.EarlierOfEntity!;
        var later = write.LaterOfEntity;

        earlier.LaterOfEntity = later;

        if (later is not null)
        {
            later.EarlierOfEntity = earlier;
        }

        write.EarlierOfEntity = null;
        write.LaterOfEntity = null;
    }

    // Enters the barrier of the close, with the scope the write leaves it by, and begins the wait for the
    // position of the session, if there is one, so that the write is inside the barrier from its wait on
    // (docs/design/write-path.md, "The order of writes to one entity"); waited completes when the position
    // is published. False, with the refusal and outside the barrier, by the precedence of
    // docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance", each decision reading its
    // evidence, then the word or the token as its stage ranks them. Refused by the barrier, which refuses
    // only after Closed, at the call: the token (OperationCanceledException), then Closed
    // (ObjectDisposedException). Inside the barrier, with a session: Faulted (Unavailable), then the token,
    // then a session of another history (HistoryMismatch); then the wait decides as a wait for a position.
    // Without a session the write is decided at its admission (Start).
    //
    // The session is bound to the history of this database here, when the write is admitted and before
    // it runs (PositionClock.Bind; docs/decisions/session-consistency.md, "Facade handoff"): a session
    // of another history, and an empty one that another database bound first, is refused before anything
    // is executed. So the session of a write that committed is of this history, and moving it to the
    // position of the write cannot fail: the result of a commit is never replaced by a failure of the
    // session (ReturnOwnOutcome, GiveOutcome).
    private bool TryEnter(LatticeSession? session, CancellationToken cancellationToken, out CloseBarrier.Scope scope, out ValueTask waited,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out Exception? refusal)
    {
        waited = default;
        refusal = null;

        if (!_barrier.TryEnter(out scope))
        {
            var closed = _lifecycle.Read();

            refusal = cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken) : closed.ReadRefusal();

            return false;
        }

        if (session is null)
        {
            return true;
        }

        var otherHistory = session.MinPosition is { } position && position.History != _clock.History;
        var cancelled = cancellationToken.IsCancellationRequested;
        var state = _lifecycle.Read();

        if (state.IsFaulted)
        {
            refusal = InstanceLifecycle.FaultedRefusal();
        }
        else if (cancelled)
        {
            refusal = new OperationCanceledException(cancellationToken);
        }
        else if (otherHistory)
        {
            refusal = PositionClock.OtherHistory();
        }
        else
        {
            try
            {
                _clock.Bind(session);
                waited = _clock.WaitAsync(session, _synchronizationTimeout, cancellationToken);

                return true;
            }
            catch (Exception exception)
            {
                refusal = exception;
            }
        }

        scope.Dispose();
        scope = default;

        return false;
    }

    // A write with a session whose position is not published yet, inside the barrier: admitted once it
    // is, so it takes its place among the writes of its entity when the wait ends, and decided there
    // (Start); a wait that fails leaves the barrier with its failure.
    private async ValueTask<LatticeWriteResult> AdmitAfterAsync(
        ValueTask waited,
        CloseBarrier.Scope scope,
        WriteSubmission submission,
        LatticeSession? session,
        CancellationToken cancellationToken)
    {
        try
        {
            await waited.ConfigureAwait(false);
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        var outcome = Admit(submission, session, scope, cancellationToken);
        // A caller can keep the task long after admission. The pending write
        // now owns its inputs and releases them when the decision is made.
        submission = default;
        return await outcome.ConfigureAwait(false);
    }

    // The same for a forwarded write: a wait that fails is its refusal, recorded before it leaves the
    // barrier, and nothing of it runs after that. The task never fails, and no one awaits it.
    private async Task ForwardAfterAsync(
        ValueTask waited,
        CloseBarrier.Scope scope,
        WriteSubmission submission,
        LatticeSession? session)
    {
        try
        {
            await waited.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            submission.Forwarded!.Refuse(exception);
            scope.Dispose();

            return;
        }

        _ = Admit(submission, session, scope, CancellationToken.None);
    }

    // Both paths meet after the session wait. A forwarded request already
    // carries the identity captured on its originating node.
    private ValueTask<LatticeWriteResult> Admit(in WriteSubmission submission, LatticeSession? session,
        CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        var id = submission.Forwarded?.Operation.Id ?? session?.RetryOperationId ?? default;
        var started = _operationTime.GetTimestamp();
        var reserved = false;
        try
        {
            if (_store is { } store)
            {
                if (!id.IsValid && store.RotationDue)
                {
                    return AdmitAfterRotationAsync(submission, started, session, scope, cancellationToken);
                }
            }
            else if (submission.IsDelete)
            {
                var room = _receipts!.ReserveDeleteAsync(id, started, submission.Forwarded?.Deadline, cancellationToken);
                if (!room.IsCompletedSuccessfully)
                {
                    return AdmitAfterRoomAsync(room, submission, id, started, session, scope, cancellationToken);
                }

                reserved = room.Result;
            }
        }
        catch (Exception failure)
        {
            return RefuseBeforeAdmission(submission.Forwarded, scope, id, failure);
        }

        return Identify(submission, id, started, reserved, session, scope, cancellationToken);
    }

    private async ValueTask<LatticeWriteResult> AdmitAfterRoomAsync(ValueTask<bool> room, WriteSubmission submission,
        LatticeOperationId id, long started, LatticeSession? session, CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        bool reserved;
        try
        {
            reserved = await room.ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            return await RefuseBeforeAdmission(submission.Forwarded, scope, id, failure).ConfigureAwait(false);
        }

        var result = Identify(submission, id, started, reserved, session, scope, cancellationToken);
        submission = default;
        return await result.ConfigureAwait(false);
    }

    private ValueTask<LatticeWriteResult> Identify(in WriteSubmission submission, LatticeOperationId id,
        long started, bool reserved, LatticeSession? session, CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        try
        {
            if (!id.IsValid)
            {
                var fresh = new LatticeOperationId(_clock.History, Generation, Guid.NewGuid());
                if (_capture is not null)
                {
                    // The observer owns no database lock or close barrier. It
                    // can veto the call or even close the database itself.
                    scope.Dispose();
                    scope = default;
                    _capture(fresh);
                    scope = _barrier.Enter();
                }

                // A veto may throw an exception from an earlier operation.
                // Only failures after the observer returns belong to this ID.
                id = fresh;
            }

            if (_store is { } store)
            {
                if (id.History != _clock.History)
                {
                    throw PositionClock.OtherHistory();
                }

                return AdmitDurableAsync(store, submission, id, started, session, scope, false, false, cancellationToken);
            }

            var operation = Identity(submission, id);
            var outcome = Execute(submission, session, scope, operation, ref reserved, out var duplicate, cancellationToken);
            return duplicate is { } replay
                ? ReplayAsync(replay, submission, id, started, session, scope, cancellationToken)
                : outcome;
        }
        catch (Exception failure)
        {
            if (reserved)
            {
                lock (_writes)
                {
                    _receipts!.ReleaseReservation();
                }
            }

            return RefuseBeforeAdmission(submission.Forwarded, scope, id, failure);
        }
    }

    private OperationIdentity Identity(in WriteSubmission submission, LatticeOperationId id) =>
        submission.Forwarded?.Operation ?? new OperationIdentity(id,
            submission.Members is { } members
                ? RequestEncoding.Fingerprint(SchemaFingerprint, members)
                : RequestEncoding.Fingerprint(SchemaFingerprint, submission.Table!, submission.Kind, submission.Key,
                    submission.Values, submission.Update, submission.ExpectedRevision, submission.KeyWidths));

    private static ValueTask<LatticeWriteResult> RefuseBeforeAdmission(ForwardedOrigin? forwarded, CloseBarrier.Scope scope,
        LatticeOperationId id, Exception failure)
    {
        if (failure is BudgetRefusedException rejected)
        {
            failure = WriteRejection.Of(rejected.Limit);
        }

        if (failure is LatticeException refusal && id.IsValid)
        {
            refusal.OperationId = id;
        }

        var outcome = ReturnOwnOutcome(null, forwarded, default, failure);
        scope.Dispose();
        return outcome;
    }

    private Action<Task>? JoinObserver(ForwardedOrigin? forwarded)
    {
        if (forwarded is null)
        {
            return _uncertainJoin;
        }

        return forwarded.Attempt is not null ? forwarded.Observe : null;
    }

    private async ValueTask<LatticeWriteResult> ReplayAsync(ValueTask<OperationAnswer> duplicate, WriteSubmission submission,
        LatticeOperationId id, long started, LatticeSession? session, CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        var forwarded = submission.Forwarded;
        OperationAnswer answer;
        try
        {
            // A direct single write has no input reservation while joining.
            // Only its command outcomes need to be filled on completion.
            UpdateReplies? updates = null;
            if (forwarded is null && submission.Members is null)
            {
                updates = UpdateReplies.Of(submission.Update);
                submission = duplicate.IsCompletedSuccessfully ? new WriteSubmission(Key: submission.Key) : default;
            }

            answer = await OperationReceipts.JoinAsync(duplicate, id, started, _operationTime, _admissionTimeout,
                cancellationToken, JoinObserver(forwarded)).ConfigureAwait(false);
            if (answer.Failure(submission) is { } failure)
            {
                throw failure;
            }

            if (forwarded is null && answer.Updates.Count != 0)
            {
                updates ??= UpdateReplies.Of(submission.Members!);
                updates!.Apply(answer.Updates.Bits);
            }
        }
        catch (Exception failure)
        {
            return await RefuseBeforeAdmission(forwarded, scope, id, failure).ConfigureAwait(false);
        }

        if (forwarded is not null)
        {
            forwarded.ReleaseInput();
            forwarded.Replies.Replay(forwarded.CorrelationId, answer.Result, answer.Updates);
        }
        else
        {
            session?.Advance(answer.Result.Position);
        }

        scope.Dispose();
        return answer.Result;
    }

    // The call of a write inside the barrier of the close (docs/design/write-path.md, "One write, and a
    // group"): one hold of the lock that admits it and, when nothing makes it wait, prepares, dispatches and
    // publishes it; then the outcome, or the task when it waits. The scope its call entered the barrier
    // with is moved here. The write leaves the barrier once its outcome is given: by its call when it ends
    // in the hold of its call, whose record serves the next write at once; otherwise from its own state,
    // which takes the scope over before another thread can give the outcome (PendingWrite.HoldScope,
    // GiveOutcome).
    private ValueTask<LatticeWriteResult> Execute(
        in WriteSubmission submission,
        LatticeSession? session,
        CloseBarrier.Scope scope,
        in OperationIdentity operation,
        ref bool reserved,
        out ValueTask<OperationAnswer>? duplicate,
        CancellationToken cancellationToken)
    {
        var hold = default(Hold);
        PendingWrite write;
        LatticeWriteResult result = default;
        Exception? failure = null;
        var large = false;
        var forwarded = submission.Forwarded;

        lock (_writes)
        {
            if (reserved)
            {
                _receipts!.ReleaseReservation();
                reserved = false;
            }

            if (_lifecycle.Read().IsFaulted)
            {
                throw InstanceLifecycle.FaultedRefusal();
            }

            cancellationToken.ThrowIfCancellationRequested();
            duplicate = _receipts!.Admit(operation, submission, out var updates);
            if (duplicate.HasValue)
            {
                return default;
            }

            write = _spare ?? new PendingWrite(this);
            _spare = null;
            write.Begin(submission, operation.Id, updates, session, cancellationToken, ++_admitted);
            _queued++;
            hold.Own = write;

            Start(write, ref hold);
            StartReadyAndCommit(ref hold);

            if (!hold.OwnEnded)
            {
                write.HoldScope(ref scope);
                AddWaiter(write);
            }
            else
            {
                result = write.Outcome;
                failure = write.Failure;
                large = write.Prepared?.EncodedSize > CommitGroup.MaxEncodedSize;

                // No task or registration escaped, so the next caller can reuse this record as soon as the lock is
                // free; the call still owns the barrier scope. A forwarded write whose deadline was armed is let go
                // instead: its withdrawal may already be queued.
                if (forwarded is { DeadlineArmed: true })
                {
                    write.Registration.Unregister();
                }
                else
                {
                    write.ResetAfterItsCall();
                    _spare = write;
                }
            }
        }

        CarryOutDecisions(ref hold);

        if (!hold.OwnEnded)
        {
            return WaitForOutcome(write, hold.ResolveHere);
        }

        // Give a caller woken by this release a chance before a large writer takes the lock again.
        if (large)
        {
            Thread.Yield();
        }

        var own = ReturnOwnOutcome(session, forwarded, result, failure);
        scope.Dispose();
        return own;
    }

    // After the lock: the pending record owns the barrier. A last try on this thread
    // can still complete the write here, before any task or registration escapes.
    private ValueTask<LatticeWriteResult> WaitForOutcome(PendingWrite write, bool resolveHere)
    {
        if (resolveHere && _memory.Resolve(own: true))
        {
            var own = ReturnOwnOutcome(write.Session, write.Forwarded, write.Outcome, write.Failure);
            write.LeaveBarrier();
            return own;
        }

        // A forwarded write registered its deadline when it began to wait (PendingWrite.ArmDeadline).
        if (write.Forwarded is null && write.Token.CanBeCanceled)
        {
            Register(write);
        }

        return write.Task;
    }

    // The outcome of a write its call gives itself: its session moves to its position, which cannot fail
    // for a session bound at admission (TryEnter), and the call returns; the caller then leaves the
    // barrier of the close (Admit). A forwarded write has its refusal recorded as its reply before it
    // leaves, and its success was recorded by the hold that published it; its task carries nothing, since
    // no one looks at it (Forward).
    private static ValueTask<LatticeWriteResult> ReturnOwnOutcome(LatticeSession? session, ForwardedOrigin? forwarded, LatticeWriteResult result,
        Exception? failure)
    {
        if (forwarded is not null)
        {
            if (failure is not null)
            {
                forwarded.Refuse(failure);
            }

            return default;
        }

        if (failure is null)
        {
            session?.Advance(result.Position);
        }

        return failure is null ? new ValueTask<LatticeWriteResult>(result) : ValueTask.FromException<LatticeWriteResult>(failure);
    }

    // Registers the cancellation of the token of a write that waits. A token already cancelled hands its
    // withdrawal to the pool at once. The registration is kept under the lock, so that the end of the
    // write, which unregisters it, finds it, or the write has ended before and it is unregistered here.
    private void Register(PendingWrite write)
    {
        var registration = write.RegisterWithdrawal();
        bool ended;

        lock (_writes)
        {
            ended = write.State == PendingWriteStateEnum.Completed;

            if (!ended)
            {
                write.Registration = registration;
            }
        }

        if (ended)
        {
            registration.Unregister();
        }
    }

    // Under the lock: the way of a write that may go on now — at its admission, at the end of the write
    // before it in its chain, or at the end of a resolution that deferred it. The decision of a write
    // inside the barrier before its dispatch (docs/design/milestone-1-engine-contract.md, "The lifecycle of
    // an instance"): the token is read, then the word, and a fault outranks the token. So after a fault a
    // write ends here, before it enters a list the fault has ended. A write withdrawn while it waited ends
    // here, before anything is prepared for it, whether or not the thread of the pool its cancellation went
    // to, or the timer of its deadline, has run (PendingWrite.IsWithdrawn).
    private void Start(PendingWrite write, ref Hold hold)
    {
        var cancelled = write.IsWithdrawn(_operationTime);

        if (_lifecycle.Read().IsFaulted)
        {
            DecideFailure(write, InstanceLifecycle.FaultedRefusal(), ref hold);

            return;
        }

        if (cancelled)
        {
            DecideFailure(write, new OperationCanceledException(write.Token), ref hold);

            return;
        }

        if (FindLastSharing(write) is { } last)
        {
            // Two single writes of one entity keep its chain. A write batch, or a single write whose latest
            // earlier write of its entity is a batch, waits for that one write (docs/design/write-path.md, "One
            // way to wait for another write"). Why the write found has nothing behind it, and no cycle forms:
            // docs/design/write-path.md.
            if (write.Members is not null || last.Members is not null)
            {
                WaitForWrite(write, last);

                return;
            }

            // The latest earlier write of the entity has no write behind it: one admitted after it would
            // be the latest.
            last.LaterOfEntity = write;
            write.EarlierOfEntity = last;
            write.State = PendingWriteStateEnum.Chained;

            return;
        }

        if (!_memory.DeferIfLater(write))
        {
            Prepare(write, ref hold);
        }
    }

    // Under the lock: an immediate write never enters the index or hashes a key for it.
    private PendingWrite? FindLastSharing(PendingWrite write) =>
        _newestWaiter is null ? null : _waitingEntities.Predecessor(write, _newestWaiter);

    // Under the lock: prepares the write, which has no earlier write of its entity that has not
    // completed, and puts it into the queue of the prepared writes; or ends it, makes it wait for the write
    // that holds a value of a unique index, or begins its resolution (docs/design/write-path.md, "The refusal").
    private void Prepare(PendingWrite write, ref Hold hold)
    {
        PreparationEnum preparation;
        PreparedWrite? prepared;
        LatticeException? refusal;

        try
        {
            preparation = TryPrepareTwice(write, ref hold, out prepared, out refusal);
        }
        catch (RetirementInvariantException exception)
        {
            FaultPreparation(write, exception, ref hold);

            return;
        }
        catch (Exception exception)
        {
            DecideFailure(write, exception, ref hold);

            return;
        }

        if (preparation == PreparationEnum.RefusedForMemory)
        {
            _memory.Begin(write, refusal!, ref hold);
            return;
        }

        if (preparation == PreparationEnum.DecidedByValue)
        {
            return;
        }

        // Once the write has all it needs, the standing reserves of the indexes it changes are topped up
        // (docs/design/write-path.md, "The refusal").
        if (TryQueue(write, prepared!, ref hold))
        {
            try
            {
                _changes.TopUp(prepared!.Changes);
            }
            catch (RetirementInvariantException exception)
            {
                // Growing the pool can also replace a directory of the arena.
                _prepared.Remove(write);
                FaultPreparation(write, exception, ref hold);
            }
        }
    }

    // Under the lock: a write whose preparation ended goes into the queue of the prepared writes; or,
    // when its token was cancelled meanwhile, it gives back what it prepared and ends cancelled: its
    // token is honored when its preparation ends, before it can be dispatched. False when it ended.
    private bool TryQueue(PendingWrite write, PreparedWrite prepared, ref Hold hold)
    {
        if (write.Token.IsCancellationRequested)
        {
            _changes.Release(prepared.Changes);
            DecideFailure(write, new OperationCanceledException(write.Token), ref hold);

            return false;
        }

        write.Prepared = prepared;
        write.State = PendingWriteStateEnum.Prepared;
        _prepared.Append(write);

        return true;
    }

    // Under the lock: the preparation of a write with the first two tries of a refusal of the arena
    // (docs/design/write-path.md, "The refusal"), each through TryPrepare, which says what each ends with
    // (PreparationEnum). Its token is honored at the end of each try the arena refused, with
    // OperationCanceledException.
    private PreparationEnum TryPrepareTwice(PendingWrite write, ref Hold hold, out PreparedWrite? prepared, out LatticeException? refusal)
    {
        var preparation = TryPrepare(write, ref hold, out prepared, out refusal);

        if (preparation == PreparationEnum.RefusedForMemory)
        {
            preparation = _memory.Retry(write, ref hold, out prepared, ref refusal);
        }

        return preparation;
    }

    // Under the lock: one try of the preparation of the write (WriteExecutor.TryPrepare), which every
    // preparation passes through, so that a value of a unique index is decided in one place, where the
    // writes prepared and not published are known (docs/design/write-path.md, "A value of a unique index"): Prepared,
    // with the prepared write; RefusedForMemory, with the refusal of the arena; DecidedByValue when the write
    // was refused for a value or waits for the write that holds one, a value a published root holds
    // (DecideTakenValue) or one a prepared write claims (WaitsForClaim). Inlined, so that a preparation
    // makes the one call of the executor it made before there were unique indexes: left out of line, this
    // try is a call of its own on every write (JIT listing at full optimization).
    //
    // The first try of an ordinary write reserves its estimate in the budget (Estimate), which its end
    // releases (MarkCompleted): a refusal of the estimate is a refusal for memory, before anything is
    // prepared. A structure that cannot grow in the budget refuses with BudgetRefusedException, after the
    // preparation gave back what it took: a refusal for memory, or for a root slot the table cannot address.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PreparationEnum TryPrepare(PendingWrite write, ref Hold hold, out PreparedWrite? prepared, out LatticeException? refusal)
    {
        if (write.Estimate == 0 && !TryReserveEstimate(write))
        {
            prepared = null;
            refusal = write.Members is null ? RootWriter.RefusalForMemory(write.Table.Layout) : WriteRejection.Of(LatticeLimitEnum.Memory);
            return PreparationEnum.RefusedForMemory;
        }

        try
        {
            return PrepareWrite(write, ref hold, out prepared, out refusal);
        }
        catch (BudgetRefusedException exception)
        {
            prepared = null;
            refusal = WriteRejection.Of(exception.Limit);
            return PreparationEnum.RefusedForMemory;
        }
    }

    // Under the lock: reserves the estimate of a write at its first try (docs/design/storage-and-maintenance.md,
    // "The memory budget"): for a single write made here the ordinary estimate, the retained composite key and,
    // for a partial update, the encoded length of its commands; for a forwarded write the estimate its request
    // gave (ForwardedOrigin.Estimate). The members of a batch made here are charged by its builder, so it reserves
    // nothing. The record of the outcomes of the commands of an update is made here, after its admission, on
    // either kind of master (TryMakeUpdates). False when the budget cannot hold them.
    private bool TryReserveEstimate(PendingWrite write)
    {
        if (write.Updates is { Count: not 0, Bits: null } && !TryMakeUpdates(write))
        {
            return false;
        }

        long estimate;
        if (write.Forwarded is { } forwarded)
        {
            estimate = forwarded.Estimate;
        }
        else if (write.Members is not null)
        {
            return true;
        }
        else
        {
            var commands = write.Update is { } update ? UpdateCommands.Length(write.Table.Layout.Structure, update.Commands) : 0;
            var key = write.Key.LocalBytes(write.Kind, write.Table.EntityType);
            estimate = BatchInputCharge.WriteBytes(checked(commands + key));
        }

        if (!_budget.TryReserve(estimate))
        {
            return false;
        }

        write.Estimate = estimate;
        return true;
    }

    // Under the lock, at the first try of an update: the record of the outcomes of its commands, which the write
    // shares with its receipt on a MemoryOnly master and with its attempt on a durable one (DurableAdmissions);
    // false when the budget cannot hold it.
    private bool TryMakeUpdates(PendingWrite write)
    {
        var length = UpdateOutcome.BitmapLength(write.Updates.Count);
        if (!_budget.TryReserve(MemoryBudget.ArrayBytes<byte>(length)))
        {
            return false;
        }

        write.Updates = write.Updates with { Bits = new byte[length] };
        _receipts?.ShareUpdates(write);
        return true;
    }

    private PreparationEnum PrepareWrite(PendingWrite write, ref Hold hold, out PreparedWrite? prepared, out LatticeException? refusal)
    {
        if (write.Members is not null)
        {
            return TryPrepareBatch(write, ref hold, out prepared, out refusal);
        }

        var reservation = _executor.TryPrepare(write, out prepared, out refusal, out var taken);

        if (reservation == ReservationEnum.RefusedForMemory)
        {
            return PreparationEnum.RefusedForMemory;
        }

        if (reservation == ReservationEnum.KeyTaken)
        {
            DecideTakenValue(write, taken, operation: null, ref hold);

            return PreparationEnum.DecidedByValue;
        }

        if (write.Table.HasUniqueIndex && HoldsPreparedMemory() && WaitsForClaim(write, prepared!))
        {
            prepared = null;

            return PreparationEnum.DecidedByValue;
        }

        return PreparationEnum.Prepared;
    }

    // Under the lock: one try of the preparation of a write batch (WriteExecutor.TryPrepareBatch), with the
    // outcomes of TryPrepare for the batch as a whole: a value of a unique index is decided as for a single
    // write, over the changes of all its members (docs/design/write-path.md, "A value of a unique index").
    private PreparationEnum TryPrepareBatch(PendingWrite write, ref Hold hold, out PreparedWrite? prepared, out LatticeException? refusal)
    {
        // Only writes restarted together after a wait can meet another prepared
        // batch in MemoryOnly. A normal call publishes before leaving this hold.
        var keepClaims = _persistence is not MemoryOnlyPersistence || write.IsWaiter;
        var reservation = _executor.TryPrepareBatch(write, keepClaims, out prepared, out refusal, out var taken, out var failing);

        if (reservation == ReservationEnum.RefusedForMemory)
        {
            return PreparationEnum.RefusedForMemory;
        }

        if (reservation == ReservationEnum.KeyTaken)
        {
            DecideTakenValue(write, taken, failing, ref hold);

            return PreparationEnum.DecidedByValue;
        }

        if (HoldsPreparedMemory() && WaitsForClaim(write, prepared!))
        {
            prepared = null;

            return PreparationEnum.DecidedByValue;
        }

        return PreparationEnum.Prepared;
    }

    // Under the lock, after a preparation that found a value of a unique index taken on the state it leaves
    // (ReservationEnum.KeyTaken, with what it found): when a published root of another entity holds it and
    // that entity has a prepared write that gives the value up, a delete or a key move, the write waits for
    // it; otherwise, also when that write keeps the value, or when two members of a batch claim it, the
    // write is refused (Violation). The operation is the place of the failing member of a batch, null for a
    // single write. Never inlined: it is cold, and inlined into the try of a preparation (TryPrepare) it puts
    // 334 bytes and 14 branches into TryPrepareTwice, which every write runs (JIT listing at full
    // optimization, x64: 548 bytes where it was 882).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DecideTakenValue(PendingWrite write, in TakenValue taken, int? operation, ref Hold hold)
    {
        if (taken.Owner != default && HoldsPreparedMemory() && FindWriteThatFrees(taken.Index, taken.Owner) is { } holder)
        {
            WaitForWrite(write, holder);

            return;
        }

        DecideFailure(write, Violation(write, taken.Index, operation), ref hold);
    }

    // Under the lock, for a write just prepared and reserved, while writes hold prepared memory: when a
    // prepared and unpublished write of another entity claims a value a change of the write sets or moves,
    // which the published state does not show, the write gives back what it prepared and waits for that
    // write, true; false when none does. A delete sets no value. A single write comes here only for an
    // entity type with a unique index (TryPrepare).
    private bool WaitsForClaim(PendingWrite write, PreparedWrite prepared)
    {
        foreach (ref readonly var change in prepared.Changes)
        {
            if (change.Kind != ChangeKindEnum.Delete && change.Table.HasUniqueIndex && FindClaimant(change) is { } holder)
            {
                _changes.Release(prepared.Changes);
                prepared.Withdraw();
                WaitForWrite(write, holder);

                return true;
            }
        }

        return false;
    }

    // Under the lock, while writes hold prepared memory: the prepared and unpublished write of another
    // entity with a change that claims a value of a unique index the change given sets or moves, which the
    // published state does not show (Entities.ChangePublisher.ClaimsSameKey); null when there is none. A
    // prepared batch answers through its sorted claims, not by a scan of its changes (Entities.UniqueClaims).
    private PendingWrite? FindClaimant(in PreparedChange change)
    {
        foreach (var held in PreparedNow)
        {
            if (held.Claims is { } claims
                ? claims.Claims(change)
                : held.Changes.Length == 1 && _changes.ClaimsSameKey(change, held.Changes[0]))
            {
                return held.Write;
            }
        }

        return null;
    }

    // Under the lock, while writes hold prepared memory: the prepared and unpublished write with a change of
    // the entity of the root entry given, whose published root holds a value of the unique index at the
    // place given, when that change gives the value up (Entities.ChangePublisher.Frees); null when there is
    // none or it keeps the value. Only one write of an entity is prepared at a time, so its write is found by
    // its root entry; a prepared batch finds it among its sorted root entries (Entities.UniqueClaims).
    private PendingWrite? FindWriteThatFrees(int index, RootHandle owner)
    {
        foreach (var held in PreparedNow)
        {
            if (held.Claims is { } claims
                ? claims.Frees(owner, index)
                : held.Changes.Length == 1 && held.Changes[0].Handle == owner && _changes.Frees(held.Changes[0], index))
            {
                return held.Write;
            }
        }

        return null;
    }

    // Under the lock: the writes prepared and not published, which the searches for the holder of a value
    // walk (PreparedWrites).
    private PreparedWrites PreparedNow => new(_prepared.First, _groupPending ? _group.Writes : []);

    // A holder wakes only its own waiters, in the order in which they began to wait.
    // They check all their entities and unique values again before preparing.
    private static void WaitForWrite(PendingWrite write, PendingWrite holder)
    {
        write.Holder = holder;
        write.State = PendingWriteStateEnum.WaitingForWrite;
        holder.Waiters.Append(write);
    }

    private static void ReleaseWaitersOf(PendingWrite holder, ref Hold hold)
    {
        while (holder.Waiters.TakeFirst() is { } waiter)
        {
            waiter.Holder = null;
            hold.AddReady(waiter);
        }
    }

    // The refusal of a write that would give a value of a unique index a second owner, made in this one
    // place: UniqueConstraintViolation with the name of the index at the place given (decision on unique
    // indexes); for a write batch, of the entity type of its failing member, whose place, the operation, is
    // LatticeException.OperationIndex (WriteExecutor.TryPrepareBatch). The write changed nothing.
    private static LatticeException Violation(PendingWrite write, int index, int? operation)
    {
        var (table, key) = operation is { } place ? (write.Members![place].Table, write.Members[place].Key) : (write.Table, write.Key);
        var definition = table.Indexes[index].Definition;
        if (write.Forwarded is { } origin)
        {
            // The child has the attempted key. Keep just the index identity
            // for the reply, so no key survives here in a recorded refusal.
            origin.IndexId = definition.Id;
        }

        return new LatticeException(
            LatticeErrorEnum.UniqueConstraintViolation,
            $"{table.EntityType.Name} '{key}' would take a value of the unique index {definition.Name} that another entity holds; nothing was written.")
        {
            IndexName = definition.Name,
            AttemptedKey = write.Forwarded is null ? key.AttemptedKey() : null,
            OperationIndex = operation,
        };
    }

    // Under the lock: the write enters the list of the writes admitted that waited, last, unless it is
    // in it.
    private void AddWaiter(PendingWrite write)
    {
        if (write.IsWaiter)
        {
            return;
        }

        write.IsWaiter = true;
        write.Older = _newestWaiter;

        if (_newestWaiter is null)
        {
            _oldestWaiter = write;
        }
        else
        {
            _newestWaiter.Newer = write;
        }

        _newestWaiter = write;
        _waitingEntities.Add(write);
    }

    // Under the lock: the write leaves the list of the writes admitted that waited, when it is in it.
    // Returns the write that became the oldest of the list by it, or null when the write was not the
    // oldest, was not in the list, or was its last.
    private PendingWrite? RemoveWaiter(PendingWrite write)
    {
        if (!write.IsWaiter)
        {
            return null;
        }

        _waitingEntities.Remove(write);
        var older = write.Older;
        var newer = write.Newer;

        if (older is null)
        {
            _oldestWaiter = newer;
        }
        else
        {
            older.Newer = newer;
        }

        if (newer is null)
        {
            _newestWaiter = older;
        }
        else
        {
            newer.Older = older;
        }

        write.Older = null;
        write.Newer = null;
        write.IsWaiter = false;

        return older is null ? newer : null;
    }

    // Under the lock: whether a write is prepared and not published, and so holds prepared memory: one
    // is in the queue, or in the group, from the first write the group being formed took (FormGroup)
    // to its publication. Every prepared write that is not published is in one of the two, so the
    // answer is that of the whole state at every moment of a hold, also while a group is formed and a
    // write withdrawn there ends.
    public bool HoldsPreparedMemory() => !_prepared.IsEmpty || _groupPending;

    // Under the lock: the arrays of the executor, for the inspection of the tests (EngineDatabase.InspectHeld).
    public void ReportHeld(List<HeldArray> held)
    {
        _executor.ReportHeld(held);
        _waitingEntities.ReportHeld(held);
        _receipts?.ReportHeld(held);
        _store?.Unsaved.ReportHeld(held);
    }

    // Under the lock: as long as a write can go on, it goes on: the writes made ready start, and the
    // queue of the prepared writes is handed to the persistence step whenever no group is in it. The loop
    // is left only when no write is ready (see Hold). At the end a resolved write that no longer has
    // anything to wait for goes on to step 3.
    private void StartReadyAndCommit(ref Hold hold)
    {
        while (true)
        {
            if (hold.TakeReady() is { } ready)
            {
                Start(ready, ref hold);

                continue;
            }

            if (_groupPending || _lifecycle.Read().IsFaulted)
            {
                break;
            }

            if (_store is not null)
            {
                ScheduleDurable(ref hold);
                break;
            }

            if (FormGroup(ref hold))
            {
                Commit(ref hold);

                continue;
            }

            // No group was formed, and a write FormGroup withdrew may have made the next write of its
            // entity ready.
            if (!hold.HasReady)
            {
                break;
            }
        }

        _memory.CheckPreparedWrites(ref hold);
    }

    // Under the lock: the next group, from the head of the queue of the prepared writes; false when no
    // write was taken. A prepared write whose token is cancelled is withdrawn here instead of being
    // taken into the group, whether or not the thread of the pool its cancellation went to has run (see
    // the class, "Cancellation"); the next write of its entity becomes ready, and StartReadyAndCommit
    // starts it. MemoryOnly hands the group to IPersistence in this hold. For Durable the group owns
    // the writes during encoding and checks cancellation and expiry again just before handing the
    // effects to the provider. From the first write taken the group holds prepared
    // memory (_groupPending), so that a write withdrawn after it, whose end may make a refused write the
    // one being resolved, does not find nothing prepared while the group holds it (HoldsPreparedMemory).
    private bool FormGroup(ref Hold hold)
    {
        while (_prepared.First is { } write)
        {
            if (write.Token.IsCancellationRequested || (_receipts?.IsExpired(write.OperationId) ?? false))
            {
                _prepared.TakeFirst();
                _changes.Release(write.Prepared!.Changes);
                Exception failure = write.Token.IsCancellationRequested
                    ? new OperationCanceledException(write.Token)
                    : OperationReceipts.Expired(write.OperationId);
                DecideFailure(write, failure, ref hold);

                continue;
            }

            if (!_group.TryAdd(write.Prepared!))
            {
                break;
            }

            _groupPending = true;
            write.State = PendingWriteStateEnum.Dispatched;
            _prepared.TakeFirst();
        }

        var count = _group.Writes.Count;

        if (count == 0)
        {
            return false;
        }

        if (count > _largestGroup)
        {
            Volatile.Write(ref _largestGroup, count);
        }

        if (_group.EncodedSize > _largestGroupBytes)
        {
            Volatile.Write(ref _largestGroupBytes, _group.EncodedSize);
        }

        return true;
    }

    // Under the lock: the persistence step for the group formed (the dispatch), which only takes it
    // (IPersistence). A task already completed means the group is committed, and it is published in
    // this hold; otherwise the thread on which it completes publishes it (CompletePersistenceAsync).
    private void Commit(ref Hold hold)
    {
        ValueTask<CommitOutcome> persisting;

        try
        {
            persisting = _persistence!.CommitAsync(_group, CancellationToken.None);
        }
        catch (Exception exception)
        {
            FaultGroup(0, exception, ref hold);

            return;
        }

        if (!persisting.IsCompleted)
        {
            _ = CompletePersistenceAsync(persisting.AsTask());

            return;
        }

        CommitOutcome outcome;

        try
        {
            outcome = persisting.Result;
        }
        catch (Exception exception)
        {
            FaultGroup(0, exception, ref hold);

            return;
        }

        PublishGroup(outcome.FirstSequence, ref hold);
    }

    // A persistence step that did not complete at once: its group is published on the thread on which it
    // completes, never on the thread that dispatched it, which holds the lock and goes on.
    private async Task CompletePersistenceAsync(Task<CommitOutcome> persisting)
    {
        CommitOutcome outcome = default;
        Exception? failure = null;

        try
        {
            outcome = await persisting.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        var hold = default(Hold);

        lock (_writes)
        {
            if (_lifecycle.Read().IsFaulted)
            {
                // The persistence step owned the group until now. Its callers stayed inside
                // the close barrier. Even a successful return can no longer be published.
                FailDispatched(0, failure, ref hold);
            }
            else if (failure is null)
            {
                PublishGroup(outcome.FirstSequence, ref hold);
            }
            else
            {
                FaultGroup(0, failure, ref hold);
            }

            StartReadyAndCommit(ref hold);
        }

        CarryOutDecisions(ref hold);
    }

    // Under the lock: publishes the group at consecutive sequences from the first, gives its writes
    // their outcomes, and starts the next write of the chain of each. When a publication failed the
    // database faults first, before a write of the group completes, so that the end of one of them
    // begins no resolution while the writes of the group after the failure still hold prepared memory.
    private void PublishGroup(ulong firstSequence, ref Hold hold)
    {
        var published = _executor.Publish(_group, firstSequence, out var failure);
        var writes = _group.Writes;

        hold.Published = true;
        hold.Delivered |= _executor.TakeDelivered();

        if (failure is not null)
        {
            FaultGroup(published, failure, ref hold);
        }

        _groupPending = false;

        for (var index = 0; index < published; index++)
        {
            var prepared = writes[index];

            if (prepared.Write.Failure is not null)
            {
                MarkCompleted(prepared.Write, ref hold);
            }
            else
            {
                DecideSuccess(prepared.Write, new LatticeWriteResult(_clock.At(firstSequence++), prepared.ChangesEntity), ref hold);
            }
        }

        _group.Clear();
    }

    // Under the lock, for either role. Mark the fault before releasing the writes lock.
    // The automatic turn runs the returned notification after releasing it.
    public Action FaultMaintenance()
    {
        var hold = default(Hold);
        _lifecycle.FaultStorage(maintenance: true);
        hold.Faulted = true;
        RejectUndispatched(ref hold);
        StartReadyAndCommit(ref hold);
        return () => CarryOutDecisions(ref hold);
    }

    // A replacement may already be visible, but this write never reached persistence.
    private void FaultPreparation(PendingWrite write, RetirementInvariantException failure, ref Hold hold)
    {
        _lifecycle.FaultStorage(maintenance: false);
        hold.Faulted = true;
        DecideFailure(write, new LatticeException(LatticeErrorEnum.Unavailable,
            "The database faulted while preparing the write. It was not dispatched.", failure), ref hold);
        RejectUndispatched(ref hold);
    }

    // Under the lock: a failure of persistence or publication (docs/design/write-path.md, "A fault").
    private void FaultGroup(int published, Exception failure, ref Hold hold)
    {
        if (failure is RetirementInvariantException)
        {
            _lifecycle.FaultStorage(maintenance: false);
        }
        else
        {
            _lifecycle.TryFault();
        }

        hold.Faulted = true;
        FailDispatched(published, failure, ref hold);
        RejectUndispatched(ref hold);
    }

    private void FailDispatched(int published, Exception? failure, ref Hold hold)
    {
        _groupPending = false;
        var writes = _group.Writes;

        for (var index = published; index < writes.Count; index++)
        {
            var write = writes[index].Write;

            DecideFailure(write, new LatticeException(
                LatticeErrorEnum.IndeterminateOutcome,
                "The persistence step took the write, and the database faulted before it could show the outcome.",
                index == published ? failure : null), ref hold);
        }

        // A partially published prefix still needs its success notifications.
        if (published == 0)
        {
            _group.Clear();
        }
    }

    // Nothing here was dispatched. If retirement is uncertain, abandon the prepared
    // storage to the final disposal of the arena instead of walking it to give it back.
    private void RejectUndispatched(ref Hold hold)
    {
        RejectAdmissions(ref hold);
        var abandon = _lifecycle.Read().RetirementUncertain;
        while (_prepared.TakeFirst() is { } prepared)
        {
            if (!abandon)
            {
                _changes.Release(prepared.Prepared!.Changes);
            }

            DecideFailure(prepared, InstanceLifecycle.FaultedRefusal(), ref hold);
        }

        _memory.RejectWaitingForPreparedWrites(ref hold);

        for (var waiter = _oldestWaiter; waiter is not null;)
        {
            var newer = waiter.Newer;

            // A dispatched group and a write waiting for reads may still be outside
            // the lock. Refuse the writes behind them without waiting for their return.
            if (waiter.State is PendingWriteStateEnum.Dispatched or PendingWriteStateEnum.WaitingForReads)
            {
                ReleaseWaitersOf(waiter, ref hold);
                AdvanceChain(waiter, ref hold);
            }
            else if (waiter.State == PendingWriteStateEnum.WaitingForEarlier)
            {
                DecideFailure(waiter, InstanceLifecycle.FaultedRefusal(), ref hold);
            }

            waiter = newer;
        }

        // The deferred writes, the writes that wait for another write and the writes of every chain start, and
        // end with Unavailable (Start).
        _memory.ReleaseDeferred(ref hold);
    }

    // Under the lock: the next write of the chain of the write, which has ended or is published, starts.
    private static void AdvanceChain(PendingWrite write, ref Hold hold)
    {
        if (write.LaterOfEntity is { } later)
        {
            write.LaterOfEntity = null;
            later.EarlierOfEntity = null;
            hold.AddReady(later);
        }
    }

    // Under the lock: the write succeeded, and its outcome is given after the lock.
    private void DecideSuccess(PendingWrite write, LatticeWriteResult result, ref Hold hold)
    {
        write.Outcome = result.WithOperation(write.OperationId);
        write.Failure = null;
        MarkCompleted(write, ref hold);
    }

    // Under the lock: the write ends with the failure, given after the lock.
    private void DecideFailure(PendingWrite write, Exception failure, ref Hold hold)
    {
        write.Failure = failure;
        if (_store is not null && write.State is not PendingWriteStateEnum.Admitting and not PendingWriteStateEnum.Dispatched &&
            failure is LatticeException refusal && LatticeOperationStatus.IsTerminalRejection(refusal.Error))
        {
            // A semantic refusal settles only with its durable receipt.
            write.Record.LetGo();
            TryQueue(write, write.PrepareNoChange(), ref hold);
            return;
        }

        MarkCompleted(write, ref hold);
    }

    // Under the lock: the write has ended, with the outcome decided, and what waited for it starts: the
    // writes that wait for it, and the next write of its chain. Every end of a write passes here, so a
    // completed write never has a write waiting for it; AdvanceChain does nothing for a write with nothing
    // behind it, and only a test of the empty list is made when no write waits for another write.
    private void MarkCompleted(PendingWrite write, ref Hold hold)
    {
        if (_store is null)
        {
            _receipts!.Complete(write);
        }
        else
        {
            _store.Admissions.Complete(write);
        }
        write.State = PendingWriteStateEnum.Completed;
        _queued--;

        if (write.Estimate != 0)
        {
            _budget.Release(write.Estimate);
            write.Estimate = 0;
        }

        // The end of the oldest write that waited makes the next one the oldest: when it waits in step 1
        // of its resolution, it is resolved now (docs/design/write-path.md, "The refusal").
        if (RemoveWaiter(write) is { State: PendingWriteStateEnum.WaitingForEarlier } oldest && !_lifecycle.Read().IsFaulted)
        {
            _memory.StartOldest(oldest, ref hold);
        }

        if (ReferenceEquals(write, hold.Own))
        {
            hold.OwnEnded = true;
        }
        else
        {
            hold.AddEnded(write);
        }

        if (!write.Waiters.IsEmpty)
        {
            ReleaseWaitersOf(write, ref hold);
        }

        AdvanceChain(write, ref hold);
    }

    // After the lock: what the hold decided. The rest of a fault runs first, whose mark the hold set (the
    // switch of the tests and the wake of the waits for a position, EngineDatabase.Fault); the waits for a
    // position are woken after a publication; every other write that ended gets its
    // outcome; a resolution that goes on to step 3 goes to the thread pool; the switch of the tests runs
    // for a write that begins to wait in its resolution.
    private void CarryOutDecisions(ref Hold hold)
    {
        if (hold.Faulted)
        {
            _faultDatabase();
        }

        if (hold.Published)
        {
            _clock.Wake();
        }

        if (hold.Delivered)
        {
            _delivery.Wake();
        }

        for (var write = hold.Ended; write is not null;)
        {
            var next = write.NextEnded;

            write.NextEnded = null;
            GiveOutcome(write);
            write = next;
        }

        if (hold.StartDurable)
        {
            _ = InstanceWorker.Start(RunDurableAsync);
        }

        if (hold.ScheduleResolution)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_memory, preferLocal: false);
        }

        if (hold.WaitSwitch is { } offered)
        {
            _memory.RunWaitSwitch(offered);
        }
    }

    // After the lock: the outcome of a write another thread decided. Its session moves to its position,
    // which cannot fail for a session bound at admission (TryEnter), its call returns, and the write
    // leaves the barrier of the close last. A forwarded write has no call: its refusal is recorded as its
    // reply here, and its success was recorded by the hold that published it (docs/design/write-path.md, "Forwarded
    // writes"). The record is the source of the task of the call, which the caller may keep after its
    // outcome, so it lets go of the inputs of the write first, the roots of a batch among them (see the
    // class, "What a write allocates").
    private void GiveOutcome(PendingWrite write)
    {
        write.Registration.Unregister();
        write.LetGoOfInputs();

        if (write.Forwarded is { } forwarded)
        {
            if (write.Failure is { } refusal)
            {
                forwarded.Refuse(refusal);
            }
        }
        else
        {
            write.CompleteCall();
        }

        write.LeaveBarrier();
    }

    // The writes prepared and not published, those of the queue of the prepared writes in its order and
    // then those of the group in the persistence step while it is pending, for a foreach: what the searches
    // for the holder of a value walk (FindClaimant, FindWriteThatFrees). A value on the stack of a search,
    // which allocates nothing; linear in the writes it walks.
    private struct PreparedWrites
    {
        private readonly IReadOnlyList<PreparedWrite> _group;

        private PendingWrite? _next;

        private int _inGroup;

        public PreparedWrites(PendingWrite? first, IReadOnlyList<PreparedWrite> group)
        {
            _next = first;
            _group = group;
            _inGroup = -1;
            Current = null!;
        }

        public PreparedWrite Current { get; private set; }

        public readonly PreparedWrites GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_next is { } queued)
            {
                Current = queued.Prepared!;
                _next = queued.Next;

                return true;
            }

            if (++_inGroup < _group.Count)
            {
                Current = _group[_inGroup];

                return true;
            }

            return false;
        }
    }
}
