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

// The write coordinator of a master: it decides when each write is admitted, prepared, handed to the
// persistence step and published. Writes are executed one at a time under one lock, the lock of the writes,
// with a group commit at the boundary of the persistence step (docs/design/milestone-1-engine-contract.md,
// "Write coordinator and revision semantics"). docs/design/write-path.md, "Inside the coordinator", walks
// through the path: the group, the order of a call, cancellation, the refusal, unique values, what a write
// allocates, children, forwarded writes and a fault.
//
// The lock of the writes, given by the database, which takes it as well for its counters and its drain,
// and for the start, the end and the acknowledgments of the children of a master (Children.Capture). It
// protects the arena, the table of root entries, the primary indexes, the position clock, the retired
// list (WriteExecutor) and the tail of the children (Delivery.DeliveryTail), and the state of this
// class: the queue of the prepared writes, the group in the persistence step, the chains, the list of
// the writes admitted that waited, the deferred list, the write being resolved, the admission number,
// and the counters; and the mark of a fault of a master, which the coordinator sets in the lifecycle of
// the instance under it (FaultGroup), so that writes, reads and State see it at once. It is held for
// work in memory only: no I/O, no await, no code of the application; the persistence step is called
// under it and only takes the group (IPersistence). Publication may take the position clock's gate or
// a delivery cursor's gate inside the lock of the writes, never the reverse. What a hold decided for
// other threads — the fault of the database, the outcomes of their writes, the end of a resolution, the
// position notification — is carried out after the lock is released (CarryOutDecisions). A read takes no
// write lock.
//
// Why the hand-overs are ordered (the .NET memory model). Everything a write is and has passes between
// threads only under the lock of the writes, which releases what a thread wrote before it and acquires
// it on the thread that takes it next; the stores of a publication have release semantics
// (Entities.ChangePublisher), so a read that sees them sees the blocks. The outcome of a write that
// another thread completes is written under the lock and given after it, by its value source.
//
// What it guarantees. No prepared write is left with nobody to dispatch it: a holder that finds no group
// in the persistence step and prepared writes in the queue hands them over before it releases the lock
// (StartReadyAndCommit). A write is prepared only once every earlier write of its entities has
// completed, and checked against the state they left; no two writes wait for each other. Until its
// dispatch the token of a write is honored at every wait, and the thread that cancels never takes the
// lock of the writes; from the dispatch on the call returns the real outcome. A write is refused for
// memory only when it does not fit beside the stored data (docs/decisions/write-admission.md), and every
// wait before the dispatch ends (exception X6). A write prepared and published in the hold of its call
// reuses the pending record (_spare). The operation table owns the receipt after completion.
internal sealed class WriteCoordinator
{
    public static readonly TimeSpan GenerationDuration = TimeSpan.FromMinutes(1);

    private readonly OperationReceipts? _receipts;
    private readonly TimeProvider _operationTime;
    private readonly Action<LatticeOperationId>? _capture;

    // The lock of the writes (see the class).
    private readonly Lock _writes;

    private readonly WriteExecutor _executor;

    // Gives back what a prepared write that is not published took and reserved.
    private readonly ChangePublisher _changes;

    private readonly RetiredMemory _retired;

    // The budget of the instance, which the estimates of ordinary writes are reserved in.
    private readonly MemoryBudget _budget;

    private readonly ReadEpochs _epochs;

    // The lifecycle of the instance (the one of the protection of reads), which decides a write by the
    // precedence of docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance".
    private readonly InstanceLifecycle _lifecycle;

    // The tail of the transactions for the children, whose senders are woken after a hold that appended.
    private readonly DeliveryTail _delivery;

    private readonly IPersistence? _persistence;
    private readonly bool _durable;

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

    // The writes deferred while a refused write is resolved, in the order they were deferred.
    private WriteQueue _deferred;

    // The writes that wait for another write, in the order they began to wait (WaitForWrite).
    private WriteQueue _waitingForWrite;

    // The write being resolved after the arena refused it twice, from step 2 of its resolution to its
    // end; null otherwise (docs/design/write-path.md, "The refusal").
    private PendingWrite? _resolving;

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
        Action faultDatabase)
    {
        _writes = writes;
        _executor = executor;
        _group = new CommitGroup();
        _changes = changes;
        _retired = retired;
        _budget = retired.Budget;
        _epochs = epochs;
        _lifecycle = epochs.Lifecycle;
        _delivery = delivery;
        _durable = options.PersistenceMode == LatticePersistenceModeEnum.Durable;
        _persistence = persistence ?? (_durable ? null : new MemoryOnlyPersistence());
        _barrier = barrier;
        _clock = clock;
        _synchronizationTimeout = options.SynchronizationTimeout;
        SchemaFingerprint = schemaFingerprint;
        _capture = options.OperationSubmitting;
        _operationTime = operationTime;
        if (options.Role == LatticeRoleEnum.Master)
        {
            _receipts = new OperationReceipts(writes, _lifecycle, _budget, clock.History, operationTime, options);
        }

        _faultDatabase = faultDatabase;
    }

    public LatticeFingerprint SchemaFingerprint { get; }

    public long Generation => _receipts!.Generation;

    public LatticeOperationStatus Status(LatticeOperationId id) => _receipts!.Status(id);

    public void MaintainReceipts() => _receipts?.Maintain();

    public void ChangeRetention(TimeSpan retention) => _receipts!.ChangeRetention(retention);

    public void WakeAdmissions() => _receipts?.Wake();

    public void ClearReceipts() => _receipts?.Clear();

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
                case PendingWriteStateEnum.Chained:
                    // Unchain relinks the chain around the write, so its end starts no write (MarkCompleted).
                    Unchain(write);
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.Deferred:
                    _deferred.Remove(write);
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.WaitingForWrite:
                    _waitingForWrite.Remove(write);
                    write.Holder = null;
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.Prepared:
                    _prepared.Remove(write);
                    _changes.Release(write.Prepared!.Changes);
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.WaitingForEarlier:
                    DecideFailure(write, cancelled, ref hold);
                    break;

                case PendingWriteStateEnum.Resolving:
                    _resolving = null;
                    DecideFailure(write, cancelled, ref hold);
                    ReleaseDeferred(ref hold);
                    break;
            }

            StartReadyAndCommit(ref hold);
        }

        CarryOutDecisions(ref hold);
    }

    // Step 3 of the resolution of a refused write (docs/design/write-path.md, "The refusal"), on a thread of
    // the pool, once the writes it waited for in step 2 were published (PendingWrite.Execute).
    public void EndResolution(PendingWrite write)
    {
        var hold = Resolve(write, own: false);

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

        // Both local and forwarded writes reach this point before session binding,
        // operation admission or receipt retention. Durable open supports only the catalog.
        if (_durable)
        {
            scope.Dispose();
            scope = default;
            refusal = new NotSupportedException("Durable writes are not implemented yet.");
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
            if (submission.IsDelete)
            {
                var room = _receipts!.ReserveDeleteAsync(id, started, cancellationToken);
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

            var operation = submission.Forwarded?.Operation ?? new OperationIdentity(id,
                submission.Members is { } members
                    ? RequestEncoding.Fingerprint(SchemaFingerprint, members)
                    : RequestEncoding.Fingerprint(SchemaFingerprint, submission.Table!, submission.Kind, submission.Key,
                        submission.Values, submission.Update, submission.ExpectedRevision, submission.KeyWidths));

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

            answer = await _receipts!.JoinAsync(duplicate, id, started, cancellationToken).ConfigureAwait(false);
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
            var slot = _receipts!.Admit(operation, submission, out var replay);
            if (slot == 0)
            {
                duplicate = replay;
                return default;
            }

            duplicate = null;
            write = _spare ?? new PendingWrite(this);
            _spare = null;
            write.OperationId = operation.Id;
            write.Updates = _receipts.Updates(slot);
            write.Begin(submission.Table!, submission.Kind, submission.Key, submission.Values, forwarded,
                submission.ExpectedRevision, session, cancellationToken, ++_admitted);

            if (submission.Members is { } members)
            {
                write.BeginBatch(members, submission.Keys!);
            }
            else if (submission.Update is { } update)
            {
                write.Update = update;
            }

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

                // Nothing refers to the record any more: no other thread saw it, and it was never
                // registered (docs/design/write-path.md, "What a write allocates"). Only a write that ended
                // in the hold of its call comes here, and its record never held a scope: the scope stays
                // with the call, which leaves the barrier below, so a reuse of the record cannot lose one.
                write.ResetAfterItsCall();
                _spare = write;
            }
        }

        CarryOutDecisions(ref hold);

        if (hold.OwnEnded)
        {
            // A write larger than a group gives its processor up once after it released the lock (see
            // the class, "The lock of the writes"), so that a caller woken by that release can take the
            // lock before this caller takes it again.
            if (large)
            {
                Thread.Yield();
            }

            var own = ReturnOwnOutcome(session, forwarded, result, failure);

            scope.Dispose();

            return own;
        }

        // A write refused twice with nothing to wait for is resolved on the thread of its call, which
        // alone can end it while it waits for the reads here.
        if (hold.WaitsForReadsHere is not null)
        {
            var resolved = Resolve(write, own: true);

            CarryOutDecisions(ref resolved);

            if (resolved.OwnEnded)
            {
                var own = ReturnOwnOutcome(session, forwarded, write.Outcome, write.Failure);

                write.LeaveBarrier();

                return own;
            }
        }

        if (cancellationToken.CanBeCanceled)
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
        var registration = write.Token.UnsafeRegister(static state => ThreadPool.UnsafeQueueUserWorkItem((PendingWrite)state!, preferLocal: false), write);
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
    // write ends here, before it enters a list the fault has ended. A write whose token was cancelled
    // while it waited ends here, before anything is prepared for it, whether or not the thread of the pool
    // its cancellation went to has run.
    private void Start(PendingWrite write, ref Hold hold)
    {
        var cancelled = write.Token.IsCancellationRequested;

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

        if (_resolving is { } resolving && write.Admission > resolving.Admission)
        {
            write.State = PendingWriteStateEnum.Deferred;
            _deferred.Append(write);

            return;
        }

        Prepare(write, ref hold);
    }

    // Under the lock: the latest write that shares an entity with the write (PendingWrite.SharesEntityWith),
    // was admitted before it, has not completed and waited: prepared and unpublished, in a chain, deferred,
    // waiting for another write, or in a resolution; null when there is none. The write waits for it, so
    // every such wait goes to an earlier admission. Every such write is in the list of the writes
    // admitted that waited (docs/design/write-path.md, "The refusal"), and a write of the call that holds the lock
    // is the only one not in it yet, so the list is searched, from the newest write admitted before this
    // one back. Nothing is looked at, and no key is hashed, when the list is empty, as in MemoryOnly
    // outside a resolution. The search is linear in the writes that wait, and so is WriteQueue.Remove in
    // the queue and the deferred list: measured with 40,000 writes waiting behind a busy persistence
    // step, an admission took 0.6 to 0.8 ms. It never runs while the persistence step completes at once;
    // whether a durable persistence step that is busy needs a structure that finds them faster is open
    // until that step is built.
    private PendingWrite? FindLastSharing(PendingWrite write)
    {
        for (var waiter = write.IsWaiter ? write.Older : _newestWaiter; waiter is not null; waiter = waiter.Older)
        {
            if (waiter.SharesEntityWith(write))
            {
                return waiter;
            }
        }

        return null;
    }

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
            if (refusal!.Limit == LatticeLimitEnum.RootSlots && !CanReturnRootSlot())
            {
                DecideFailure(write, refusal, ref hold);
            }
            else
            {
                BeginResolution(write, ref hold);
            }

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

        if (preparation != PreparationEnum.RefusedForMemory)
        {
            return preparation;
        }

        write.Token.ThrowIfCancellationRequested();

        if (refusal!.Limit == LatticeLimitEnum.RootSlots && !CanReturnRootSlot())
        {
            return preparation;
        }

        // Refused once: what is retired is freed, and the write tries again.
        _retired.Drain();

        preparation = TryPrepare(write, ref hold, out prepared, out refusal);

        if (preparation == PreparationEnum.RefusedForMemory)
        {
            write.Token.ThrowIfCancellationRequested();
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
            refusal = RootWriter.RefusalForMemory(write.Table.Layout);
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

    // Under the lock: reserves the ordinary estimate, the retained composite key and, for
    // a partial update, the encoded length of its commands (docs/design/storage-and-maintenance.md,
    // "The memory budget"). The members of a batch are charged by its builder and a forwarded write by its
    // request (ForwardedOrigin), so they reserve nothing here. False when the budget cannot hold it.
    private bool TryReserveEstimate(PendingWrite write)
    {
        if (write.Members is not null || write.Forwarded is not null)
        {
            return true;
        }

        var commands = write.Update is { } update ? UpdateCommands.Length(write.Table.Layout.Structure, update.Commands) : 0;
        var key = write.Key.LocalBytes(write.Kind, write.Table.EntityType);
        var estimate = BatchInputCharge.WriteBytes(checked(commands + key));
        if (!_budget.TryReserve(estimate))
        {
            return false;
        }

        write.Estimate = estimate;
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
        var reservation = _executor.TryPrepareBatch(write, out prepared, out refusal, out var taken, out var failing);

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
            if (held.IsBatch ? held.ClaimsOf(_changes).Claims(change) : held.ChangesEntity && _changes.ClaimsSameKey(change, held.Change))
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
            if (held.IsBatch
                ? held.ClaimsOf(_changes).Frees(owner, index)
                : held.ChangesEntity && held.Change.Handle == owner && _changes.Frees(held.Change, index))
            {
                return held.Write;
            }
        }

        return null;
    }

    // Under the lock: the writes prepared and not published, which the searches for the holder of a value
    // walk (PreparedWrites).
    private PreparedWrites PreparedNow => new(_prepared.First, _groupPending ? _group.Writes : []);

    // Under the lock: the write waits, holding nothing, for the one other write given, in the list of the
    // writes that wait for another write; it stays the head of the chain of its entity, and starts again from
    // the beginning when that write completes (MarkCompleted). The wait ends (docs/design/write-path.md, "One
    // way to wait for another write").
    private void WaitForWrite(PendingWrite write, PendingWrite holder)
    {
        write.Holder = holder;
        write.State = PendingWriteStateEnum.WaitingForWrite;
        _waitingForWrite.Append(write);
    }

    // Under the lock, at the end of a write: the writes that wait for it become ready, in the order they began
    // to wait, and are started again from the beginning in this hold (StartReadyAndCommit), so that each
    // check runs again on what the write left. Linear in the writes that wait for another write.
    private void ReleaseWaitersOf(PendingWrite holder, ref Hold hold)
    {
        var waiting = _waitingForWrite;

        _waitingForWrite = default;

        while (waiting.TakeFirst() is { } waiter)
        {
            if (ReferenceEquals(waiter.Holder, holder))
            {
                waiter.Holder = null;
                hold.AddReady(waiter);
            }
            else
            {
                _waitingForWrite.Append(waiter);
            }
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

    // Under the lock: the resolution of a write refused twice begins (docs/design/write-path.md, "The
    // refusal"): step 1 while a write admitted before it has not completed, step 2 when it is the oldest.
    private void BeginResolution(PendingWrite write, ref Hold hold)
    {
        // The write of the call that holds the lock enters the list of the writes that waited now: every
        // write in it was admitted before it.
        AddWaiter(write);

        if (write.Older is not null)
        {
            write.State = PendingWriteStateEnum.WaitingForEarlier;
            OfferWaitSwitch(write, ref hold);

            return;
        }

        BecomeResolved(write, ref hold);
    }

    // Under the lock: the oldest write, refused twice, becomes the write being resolved (step 2), and
    // goes on to step 3 at once when no write holds prepared memory.
    private void BecomeResolved(PendingWrite write, ref Hold hold)
    {
        _resolving = write;

        if (HoldsPreparedMemory())
        {
            write.State = PendingWriteStateEnum.Resolving;
            OfferWaitSwitch(write, ref hold);

            return;
        }

        BeginWaitForReads(write, ref hold);
    }

    // Under the lock: the switch of the tests is offered to a write that begins to wait in its
    // resolution, after the lock, unless it was offered at an earlier wait.
    private static void OfferWaitSwitch(PendingWrite write, ref Hold hold)
    {
        if (!write.Waited)
        {
            hold.WaitSwitch = write;
        }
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
        _receipts?.ReportHeld(held);
    }

    private bool CanReturnRootSlot()
    {
        if (_retired.HasReusableRootSlot())
        {
            return true;
        }

        foreach (var prepared in PreparedNow)
        {
            foreach (ref readonly var change in prepared.Changes)
            {
                if (change.Handle.Generation < uint.MaxValue && change.Kind is ChangeKindEnum.Insert or ChangeKindEnum.Delete)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Under the lock: the write being resolved goes on to step 3, which waits outside every lock: on the
    // thread of its call when that call holds the lock now, otherwise on a thread of the pool.
    private void BeginWaitForReads(PendingWrite write, ref Hold hold)
    {
        write.State = PendingWriteStateEnum.WaitingForReads;

        if (ReferenceEquals(write, hold.Own) && _retired.ReadsToWaitFor() == 0)
        {
            hold.WaitsForReadsHere = write;
        }
        else
        {
            write.ResolutionPending = 1;
            hold.Scheduled = write;
        }
    }

    // Step 3 of a resolution and its end (docs/design/write-path.md, "The refusal"), outside the lock until it
    // takes it for the last try; for the write of the call that runs it when own is true.
    private Hold Resolve(PendingWrite write, bool own)
    {
        var hold = default(Hold);
        long epoch;
        Exception? cancelled = null;

        lock (_writes)
        {
            epoch = _lifecycle.Read().IsFaulted ? 0 : _retired.ReadsToWaitFor();
        }

        if (epoch != 0)
        {
            RunWaitSwitch(write);

            try
            {
                // A protected view holds its read slot until the application callback returns.
                // This wait has no timeout (exception X6) but honors the write's cancellation.
                _epochs.WaitForReadsBefore(epoch, stopOnFault: true, write.Token);
            }
            catch (OperationCanceledException exception)
            {
                cancelled = exception;
            }
        }

        lock (_writes)
        {
            if (own)
            {
                hold.Own = write;
            }

            _resolving = null;

            if (_lifecycle.Read().IsFaulted)
            {
                DecideFailure(write, InstanceLifecycle.FaultedRefusal(), ref hold);
            }
            else if (cancelled is not null)
            {
                DecideFailure(write, cancelled, ref hold);
            }
            else
            {
                TryPrepareResolved(write, ref hold);
            }

            ReleaseDeferred(ref hold);
            StartReadyAndCommit(ref hold);
        }

        // The write of the call, ended in this hold, gives its outcome itself (Admit) and does not serve the
        // next write, and when it was published its group keeps its record until the next group is formed:
        // it lets go of its inputs here, as a write does whose outcome another thread gives (GiveOutcome).
        if (hold.OwnEnded)
        {
            write.LetGoOfInputs();
        }

        return hold;
    }

    // Under the lock: the last try of a resolved write, with no other write holding prepared memory:
    // into the queue of the prepared writes, or refused for memory. A single delete that it refuses for
    // memory has one try more, with the reserve for one delete (TryPrepareReserved).
    private void TryPrepareResolved(PendingWrite write, ref Hold hold)
    {
        try
        {
            // The standing reserves of the indexes are never the reason of a refusal: every index gives
            // back what its pool holds above the lesser bound of the writes prepared, none now, and the write
            // takes its own with no top-up (docs/design/write-path.md, "The refusal").
            _retired.Drain();
            _changes.GiveBackReserves();

            var preparation = TryPrepare(write, ref hold, out var prepared, out var refusal);

            if (preparation == PreparationEnum.RefusedForMemory && write.Kind == WriteKindEnum.Delete && write.Members is null)
            {
                write.Token.ThrowIfCancellationRequested();
                preparation = TryPrepareReserved(write, ref hold, out prepared, out refusal);
            }

            if (preparation == PreparationEnum.Prepared)
            {
                _ = TryQueue(write, prepared!, ref hold);

                return;
            }

            if (preparation == PreparationEnum.DecidedByValue)
            {
                return;
            }

            // A token cancelled while it was tried ends it as cancelled, not refused. A single delete refused
            // with the reserve open is refused as any write is: the bytes of the reserve bound what a single
            // delete of the schema can charge, and the blocks the arena holds the nodes it can take
            // (Headroom.DeleteReserveBytes, Storage.Arena.HoldNodeBlocks), so that only what they do not
            // count can bring it here.
            write.Token.ThrowIfCancellationRequested();
            DecideFailure(write, refusal!, ref hold);
        }
        catch (RetirementInvariantException exception)
        {
            FaultPreparation(write, exception, ref hold);
        }
        catch (Exception exception)
        {
            DecideFailure(write, exception, ref hold);
        }
    }

    // Under the lock, on the publishing thread: the one try of a single delete that the last ordinary try of
    // its resolution refused for memory, with the reserve for one delete open (docs/design/write-path.md, "The
    // refusal"): the budget lends this thread up to the bytes of the reserve beyond its limit
    // (Storage.Budgeting.MemoryBudget.OpenReserve), and the arena gives its held blocks to the nodes of the
    // indexes (Storage.Arena.HoldNodeBlocks). The reserve is closed in a finally, before anything else of
    // the hold runs, so that no other write, and nothing of this one after its preparation, takes from it.
    // It is whole again once the delete has ended and what it retired is freed, which a later delete that
    // needs it waits for in its own resolution.
    private PreparationEnum TryPrepareReserved(PendingWrite write, ref Hold hold, out PreparedWrite? prepared, out LatticeException? refusal)
    {
        _budget.OpenReserve();

        try
        {
            return TryPrepare(write, ref hold, out prepared, out refusal);
        }
        finally
        {
            _budget.CloseReserve();
        }
    }

    // Under the lock: the deferred writes start, in their order, as the end of a resolution lets them.
    private void ReleaseDeferred(ref Hold hold)
    {
        while (_deferred.TakeFirst() is { } deferred)
        {
            hold.AddReady(deferred);
        }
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

        if (_resolving is { State: PendingWriteStateEnum.Resolving } resolving && !HoldsPreparedMemory())
        {
            BeginWaitForReads(resolving, ref hold);
        }
    }

    // Under the lock: the next group, from the head of the queue of the prepared writes; false when no
    // write was taken. A prepared write whose token is cancelled is withdrawn here instead of being
    // taken into the group, whether or not the thread of the pool its cancellation went to has run (see
    // the class, "Cancellation"); the next write of its entity becomes ready, and StartReadyAndCommit
    // starts it. The writes taken are dispatched from here on: the group is handed to the persistence
    // step next, and no token is looked at any more. From the first of them on the group holds prepared
    // memory (_groupPending), so that a write withdrawn after it, whose end may make a refused write the
    // one being resolved, does not find nothing prepared while the group holds it (HoldsPreparedMemory).
    private bool FormGroup(ref Hold hold)
    {
        _group.Clear();

        while (_prepared.First is { } write)
        {
            if (write.Token.IsCancellationRequested || _receipts!.IsExpired(write.OperationId))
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

            DecideSuccess(prepared.Write, new LatticeWriteResult(_clock.At(firstSequence + (ulong)index), prepared.ChangesEntity), ref hold);
        }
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
    }

    // Nothing here was dispatched. If retirement is uncertain, abandon the prepared
    // storage to the final disposal of the arena instead of walking it to give it back.
    private void RejectUndispatched(ref Hold hold)
    {
        var abandon = _lifecycle.Read().RetirementUncertain;
        while (_prepared.TakeFirst() is { } prepared)
        {
            if (!abandon)
            {
                _changes.Release(prepared.Prepared!.Changes);
            }

            DecideFailure(prepared, InstanceLifecycle.FaultedRefusal(), ref hold);
        }

        if (_resolving is { State: PendingWriteStateEnum.Resolving } resolving)
        {
            _resolving = null;
            DecideFailure(resolving, InstanceLifecycle.FaultedRefusal(), ref hold);
        }

        for (var waiter = _oldestWaiter; waiter is not null;)
        {
            var newer = waiter.Newer;

            // A dispatched group and a write waiting for reads may still be outside
            // the lock. Refuse the writes behind them without waiting for their return.
            if (waiter.State is PendingWriteStateEnum.Dispatched or PendingWriteStateEnum.WaitingForReads)
            {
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
        ReleaseDeferred(ref hold);

        while (_waitingForWrite.TakeFirst() is { } waiter)
        {
            waiter.Holder = null;
            hold.AddReady(waiter);
        }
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
        MarkCompleted(write, ref hold);
    }

    // Under the lock: the write has ended, with the outcome decided, and what waited for it starts: the
    // writes that wait for it, and the next write of its chain. Every end of a write passes here, so a
    // completed write never has a write waiting for it; AdvanceChain does nothing for a write with nothing
    // behind it, and only a test of the empty list is made when no write waits for another write.
    private void MarkCompleted(PendingWrite write, ref Hold hold)
    {
        _receipts!.Complete(write);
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
            BecomeResolved(oldest, ref hold);
        }

        if (ReferenceEquals(write, hold.Own))
        {
            hold.OwnEnded = true;
        }
        else
        {
            hold.AddEnded(write);
        }

        if (!_waitingForWrite.IsEmpty)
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

        if (hold.Scheduled is { } scheduled)
        {
            ThreadPool.UnsafeQueueUserWorkItem(scheduled, preferLocal: false);
        }

        if (hold.WaitSwitch is { } offered)
        {
            RunWaitSwitch(offered);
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
        else if (write.Failure is { } failure)
        {
            write.Fail(failure);
        }
        else
        {
            write.Session?.Advance(write.Outcome.Position);
            write.Succeed(write.Outcome);
        }

        write.LeaveBarrier();
    }

    // The switch of the tests, at the first wait of the resolution of a write, outside every lock
    // (Protection.RetiredMemory.RunWaitSwitch).
    private void RunWaitSwitch(PendingWrite write)
    {
        if (write.Waited)
        {
            return;
        }

        write.Waited = true;
        _retired.RunWaitSwitch();
    }

    // What one hold of the lock of the writes decided, to be carried out after it (CarryOutDecisions),
    // and the writes it has to start in the hold (StartReadyAndCommit). A value on the stack of the
    // hold: nothing is allocated for it.
    private struct Hold
    {
        // The write of the call that holds the lock, if a call does, and whether its outcome was decided.
        public PendingWrite? Own;

        public bool OwnEnded;

        // A write being resolved whose step 3 runs on the thread of its call, which holds the lock.
        public PendingWrite? WaitsForReadsHere;

        // A write being resolved whose step 3 runs on a thread of the pool.
        public PendingWrite? Scheduled;

        // A write that begins to wait in step 2 of its resolution, for the switch of the tests.
        public PendingWrite? WaitSwitch;

        // Whether a group was published, whether its publication appended to the tail of the children, and
        // whether the database faulted.
        public bool Published;

        public bool Delivered;

        public bool Faulted;

        // The writes to start in this hold, first in first out. A ready write keeps the state it waited
        // in, Chained without the write before it, Deferred outside the deferred list or WaitingForWrite
        // outside the list of the writes that wait for another write, which only Start may see; so
        // StartReadyAndCommit starts every ready write before the hold ends, and Withdraw, which takes the
        // lock, never finds one.
        private WriteQueue _ready;

        // The writes another thread's call waits for whose outcome this hold decided, linked by NextEnded.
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

    // A queue of writes, first in first out, linked through PendingWrite.Next: the queue of the prepared
    // writes, the deferred list, the writes that wait for another write, and the writes a hold has to start
    // (Hold). A write is in one of them at
    // most. A value in a field of its owner, changed in place, under the lock of the writes. The list of
    // the writes that waited, whose writes leave it from any place, and the writes a hold ended, which
    // are only pushed and walked once, have links of their own (PendingWrite.Older, Newer, NextEnded).
    private struct WriteQueue
    {
        private PendingWrite? _first;

        private PendingWrite? _last;

        public readonly bool IsEmpty => _first is null;

        // The first write, which stays in the queue; null when it is empty.
        public readonly PendingWrite? First => _first;

        public void Append(PendingWrite write)
        {
            write.Next = null;

            if (_last is null)
            {
                _first = write;
            }
            else
            {
                _last.Next = write;
            }

            _last = write;
        }

        // Takes the first write out; null when the queue is empty.
        public PendingWrite? TakeFirst()
        {
            var write = _first;

            if (write is not null)
            {
                _first = write.Next;
                write.Next = null;

                if (_first is null)
                {
                    _last = null;
                }
            }

            return write;
        }

        // Takes the write out, which the queue holds; linear in the queue (see FindLastSharing).
        public void Remove(PendingWrite write)
        {
            PendingWrite? before = null;

            for (var current = _first; current is not null; current = current.Next)
            {
                if (!ReferenceEquals(current, write))
                {
                    before = current;

                    continue;
                }

                if (before is null)
                {
                    _first = write.Next;
                }
                else
                {
                    before.Next = write.Next;
                }

                if (ReferenceEquals(_last, write))
                {
                    _last = before;
                }

                write.Next = null;

                return;
            }
        }
    }
}
