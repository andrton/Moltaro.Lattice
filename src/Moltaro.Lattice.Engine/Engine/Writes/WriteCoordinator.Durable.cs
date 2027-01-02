using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    public void Attach(DurableStore store) => _store = store;

    private ValueTask<LatticeWriteResult> AdmitDurableAsync(DurableStore store, in WriteSubmission submission,
        LatticeOperationId id, long started, LatticeOperationId repeatOf, CloseBarrier.Scope scope,
        bool waited, bool reserved, CancellationToken cancellationToken)
    {
        var admissions = store.Admissions;
        var entered = waited || admissions.TryEnter();
        var minted = !id.IsValid;
        if (minted && !entered)
        {
            return WaitForCapacityAsync(store, submission, id, started, repeatOf, scope, false, cancellationToken);
        }

        var hold = default(Hold);
        PendingWrite? write = null;
        ValueTask<OperationAnswer>? duplicate = null;
        var join = false;
        var waitForDelete = false;
        var submitting = false;

        // Set when a write made here waits for a due rotation first: whether its reserve passes to that wait with its slot.
        bool? rotation = null;
        try
        {
            // A retry can still join an active attempt when all slots are
            // taken. Only fingerprint a new request once it has room.
            if (!entered)
            {
                bool active;
                lock (_writes)
                {
                    active = admissions.Find(id) is not null;
                }

                if (!active)
                {
                    return WaitForCapacityAsync(store, submission, id, started, repeatOf, scope, false, cancellationToken);
                }
            }

            // The fingerprint and the random part of the ID are made outside the lock; a write made here reads the
            // generation of its ID under the lock below.
            var operation = Identity(submission, id);
            var fresh = minted ? Guid.NewGuid() : default;
            lock (_writes)
            {
                CheckDurableAdmission(waited, cancellationToken);
                if (minted && store.RotationDue)
                {
                    rotation = reserved;
                    entered = false;
                    reserved = false;
                }
                else if (!minted && admissions.Find(id) is { } existing)
                {
                    // An attempt never expires before its outcome: a matching repeat joins it, a different request is
                    // refused once the receipt of the attempt would have expired.
                    var now = store.Now;
                    join = existing.CanJoin(operation);
                    if (!join && existing.Expires != 0 && existing.Expires <= now)
                    {
                        return RejectExpiredAsync(store, now, id, submission.Forwarded, scope, cancellationToken);
                    }

                    duplicate = existing.Join();
                }
                else if (entered)
                {
                    // A write made here takes its new ID once it has its slot, in a generation this master has confirmed,
                    // read in the same hold of the lock that registers its attempt: the turns read the pin under this
                    // lock (DurableStore.Candidate), so none lets the generation go before the attempt holds it.
                    if (minted)
                    {
                        id = new LatticeOperationId(_clock.History, Generation, fresh);
                        operation = operation with { Id = id };
                    }

                    submitting = minted && _capture is not null;
                    write = StartAdmission(store, submission, repeatOf, scope, operation, reserved, submitting, ref hold, cancellationToken);

                    // Either the active attempt or the wait for the single delete reserve now owns the slot; a new ID
                    // is minted again after that wait, since none was given.
                    waitForDelete = write is null;
                    if (waitForDelete && minted)
                    {
                        id = default;
                    }

                    entered = false;
                    reserved = false;
                }
            }
        }
        finally
        {
            if (reserved)
            {
                admissions.ReleaseReservation();
            }

            if (entered)
            {
                admissions.Leave();
            }
        }

        if (rotation is { } handsOverReserve)
        {
            return AdmitAfterRotationAsync(store, submission, started, scope, handsOverReserve, cancellationToken);
        }

        if (duplicate is { } answer)
        {
            return join
                ? ReplayAsync(answer, submission, id, started, scope, cancellationToken)
                : WaitForLookupAsync(answer, submission, id, repeatOf, scope, started, cancellationToken);
        }

        if (write is null)
        {
            // The active ID may have settled while we checked the fingerprint.
            return WaitForCapacityAsync(store, submission, id, started, repeatOf, scope, waitForDelete, cancellationToken);
        }

        CarryOutDecisions(ref hold);
        return submitting ? Submit(store, write, scope) : WaitForOutcome(write, resolveHere: false);
    }

    // With a slot, once the attempt of a new ID is registered, so that a repeat of the ID joins it: OperationSubmitting
    // gives the ID, and the write starts only after the callback returns (FinishAdmission).
    private ValueTask<LatticeWriteResult> Submit(DurableStore store, PendingWrite write, CloseBarrier.Scope scope)
    {
        Exception? failure = null;
        try
        {
            Capture(write.OperationId, ref scope);
        }
        catch (Exception error)
        {
            failure = error;
        }

        var hold = default(Hold);
        lock (_writes)
        {
            var attempt = store.Admissions.Find(write.OperationId)!;
            write.HoldScope(ref scope);
            if (failure is null)
            {
                attempt.Submitting = false;
            }
            else
            {
                attempt.Failure = failure;
            }

            FinishAdmission(attempt, ref hold);
            StartReadyAndCommit(ref hold);
        }

        CarryOutDecisions(ref hold);
        return WaitForOutcome(write, resolveHere: false);
    }

    // Close and fault publish their marks before waking waiters. Whether a
    // slot or cancellation wakes the caller first, the marks take precedence.
    private void CheckDurableAdmission(bool waited, CancellationToken cancellationToken)
    {
        var cancelled = cancellationToken.IsCancellationRequested;
        var state = _lifecycle.Read();
        if (waited && state.IsClosed)
        {
            throw NotExecutedFailure.Because("The master closed before durable admission.");
        }

        if (state.IsFaulted)
        {
            throw NotExecutedFailure.OfFault();
        }

        if (cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    // Under Writes. A single delete whose estimate the budget refuses here waits for the separate delete
    // reserve instead. Any other write reserves its estimate at its first try, and a refusal goes to the
    // resolution, as on a MemoryOnly master (MemoryRefusal). A fresh ID has no receipt to read, so its write
    // starts now, or once its OperationSubmitting has run (Submit); the commit of its group is its durable admission.
    private PendingWrite? StartAdmission(DurableStore store, in WriteSubmission submission, LatticeOperationId repeatOf,
        CloseBarrier.Scope scope, OperationIdentity operation, bool reserved, bool submitting, ref Hold hold,
        CancellationToken cancellationToken)
    {
        // The record of the outcomes of the commands of an update is made with the estimate (TryReserveEstimate).
        var write = new PendingWrite(this);
        write.Begin(submission, operation.Id, new UpdateBitmap(submission.CommandCount(), null), cancellationToken, ++_admitted);
        if (submission.IsDelete && !reserved && !TryReserveEstimate(write))
        {
            return null;
        }

        var lookup = submission.Forwarded is not null || repeatOf.IsValid;
        store.Admissions.Add(new DurableAttempt(write, operation, lookup) { Submitting = submitting }, reserved);
        _queued++;
        if (submitting)
        {
            write.State = PendingWriteStateEnum.Admitting;
            return write;
        }

        write.HoldScope(ref scope);
        if (lookup)
        {
            write.State = PendingWriteStateEnum.AwaitingAdmission;
            ScheduleDurable(ref hold);
            return write;
        }

        Start(write, ref hold);
        if (write.State != PendingWriteStateEnum.Completed)
        {
            AddWaiter(write);
        }

        StartReadyAndCommit(ref hold);
        return write;
    }

    // A dispatched operation may finish after expiry. Its outcome belongs to
    // the original caller, not to a repeat arriving after the deadline. Keep
    // the observed time through any wait for that commit to release the session.
    private async ValueTask<LatticeWriteResult> RejectExpiredAsync(DurableStore store, long observed,
        LatticeOperationId id, ForwardedOrigin? forwarded, CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Exception failure;
        try
        {
            await ConfirmTimeAsync(store, observed, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            failure = OperationReceipts.Expired(id);
        }
        catch (Exception error)
        {
            failure = error;
        }

        return await RefuseBeforeAdmission(forwarded, scope, id, failure).ConfigureAwait(false);
    }

    // A competing retry may itself be the conflicting request. Wait only
    // for the active attempt to leave the index, then resolve this request
    // against the provider with the original ID and admission deadline.
    private async ValueTask<LatticeWriteResult> WaitForLookupAsync(ValueTask<OperationAnswer> active,
        WriteSubmission submission, LatticeOperationId id, LatticeOperationId repeatOf, CloseBarrier.Scope scope,
        long started, CancellationToken cancellationToken)
    {
        try
        {
            await OperationReceipts.JoinAsync(active, id, started, _operationTime, _admissionTimeout,
                cancellationToken, JoinObserver(submission.Forwarded)).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            return await RefuseBeforeAdmission(submission.Forwarded, scope, id, failure).ConfigureAwait(false);
        }

        var outcome = Identify(submission, id, started, false, repeatOf, scope, cancellationToken);
        submission = default;
        return await outcome.ConfigureAwait(false);
    }

    private async ValueTask<LatticeWriteResult> WaitForCapacityAsync(DurableStore store, WriteSubmission submission,
        LatticeOperationId id, long started, LatticeOperationId repeatOf, CloseBarrier.Scope scope, bool delete,
        CancellationToken cancellationToken)
    {
        ValueTask<LatticeWriteResult> outcome;
        try
        {
            try
            {
                await store.Admissions.ReserveAsync(delete, id.IsValid, started, _admissionTimeout, submission.Forwarded?.Deadline, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                if (delete)
                {
                    store.Admissions.Leave();
                }

                CheckDurableAdmission(waited: true, cancellationToken);
                throw;
            }

            outcome = AdmitDurableAsync(store, submission, id, started, repeatOf, scope, true, delete, cancellationToken);
        }
        catch (Exception failure)
        {
            outcome = RefuseBeforeAdmission(submission.Forwarded, scope, id, failure);
        }

        submission = default;
        return await outcome.ConfigureAwait(false);
    }

    private void ScheduleDurable(ref Hold hold)
    {
        if (!_running && (_store!.Admissions.HasWaiting || !_prepared.IsEmpty))
        {
            _running = true;
            hold.StartDurable = true;
        }
    }

    private async Task RunDurableAsync(StoreRun run)
    {
        var store = _store!;
        var committed = false;
        while (true)
        {
            lock (_writes)
            {
                if (!store.Admissions.HasWaiting && _prepared.IsEmpty)
                {
                    _running = false;
                    return;
                }
            }

            var hold = default(Hold);
            try
            {
                await store.EnterAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The turn was not had in time, or the wait for it failed: the writes that wait for it are refused and the
                // master goes on, unless the store has ended. A write that a refusal makes ready starts the next run.
                lock (_writes)
                {
                    _running = false;
                    if (store.Ended)
                    {
                        FaultStore(ref hold);
                    }
                    else
                    {
                        RefuseWaitingForTurn(exception, ref hold);
                    }
                }

                CarryOutDecisions(ref hold);
                return;
            }

            store.Run = run;
            try
            {
                try
                {
                    bool commit;
                    lock (_writes)
                    {
                        // Withdrawal may have removed the last write while this
                        // worker waited behind a lookup or generation change.
                        if (!store.Admissions.HasWaiting && _prepared.IsEmpty)
                        {
                            _running = false;
                            return;
                        }

                        // Fresh writes keep the prepared queue full under load; alternate so
                        // that a waiting lookup still gets a turn.
                        commit = !_prepared.IsEmpty && !(committed && store.Admissions.HasWaiting);
                        committed = commit;
                    }

                    hold = commit
                        ? await CommitDurableAsync(store).ConfigureAwait(false)
                        : await ResolveLookupsAsync(store).ConfigureAwait(false);
                }
                finally
                {
                    store.Leave();
                }
            }
            catch (Exception error)
            {
                lock (_writes)
                {
                    if (_groupPending)
                    {
                        FailDispatched(0, error, ref hold);
                    }

                    if (store.Admissions.HasWaiting || !_prepared.IsEmpty)
                    {
                        FaultStore(ref hold);
                    }

                    _running = false;
                }

                CarryOutDecisions(ref hold);
                return;
            }

            CarryOutDecisions(ref hold);
        }
    }

    // Confirms at every LeadershipCheckInterval, under the turn, that this master still leads its store, so
    // that a master whose session ended notices it even when nobody writes: it takes the store back while it
    // can, goes on while the store does not confirm and faults otherwise (DurableStore.CheckLeadershipAsync). Ends with the
    // close or the fault.
    private async Task WatchLeadershipAsync()
    {
        var store = _store!;
        while (await store.WaitForCheckAsync().ConfigureAwait(false) && !_lifecycle.Read().IsFaulted)
        {
            try
            {
                await store.CheckLeadershipAsync().ConfigureAwait(false);
            }
            catch (Exception) when (store.Ended)
            {
                // A close that ended the wait leaves nothing to fault.
                if (_lifecycle.Read().IsClosed)
                {
                    return;
                }

                FaultStore(leavesTurn: false);
                return;
            }
            catch (Exception)
            {
                // The close, or a turn not had within its deadline: the next check tries again.
            }
        }
    }

    // Faults the master, because its store has ended or work it does for itself has failed, and carries out what the fault
    // decided, once it has left the turn of the store for a caller that holds it. Nothing is allocated before the mark.
    public void FaultStore(bool leavesTurn)
    {
        var hold = default(Hold);
        try
        {
            lock (_writes)
            {
                FaultStore(ref hold);
            }
        }
        finally
        {
            if (leavesTurn)
            {
                _store!.Leave();
            }

            CarryOutDecisions(ref hold);
        }
    }

    private void FaultStore(ref Hold hold)
    {
        if (_lifecycle.TryFault())
        {
            hold.Faulted = true;
        }

        RejectUndispatched(ref hold);
        StartReadyAndCommit(ref hold);
    }

    // Under the lock: the turn of the store was not had, and the store has not ended. What waits for the publishing
    // thread is refused, as a write withdrawn before its dispatch: nothing of it was sent. The cause is the bound of the
    // turn or a failure of the wait itself.
    private void RefuseWaitingForTurn(Exception cause, ref Hold hold)
    {
        Func<Exception> refusal = cause is LatticeException
            ? StoreTurn.TimedOut
            : () => NotExecutedFailure.Because("The write could not wait for its turn at the store.", cause);
        RejectAdmissions(refusal, ref hold);
        RejectPrepared(refusal, giveBack: true, ref hold);
        StartReadyAndCommit(ref hold);
    }

    // Under the lock: the prepared writes, which no group has taken, are refused; what they reserved is given back
    // unless the state of the retirement is uncertain.
    private void RejectPrepared(Func<Exception> refusal, bool giveBack, ref Hold hold)
    {
        while (_prepared.TakeFirst() is { } prepared)
        {
            if (giveBack)
            {
                GiveBack(prepared.Prepared!);
            }

            DecideFailure(prepared, refusal(), ref hold);
        }
    }

    private void RejectAdmissions(Func<Exception> refusal, ref Hold hold)
    {
        if (_store?.Admissions is not { HasWaiting: true } admissions)
        {
            return;
        }

        foreach (var attempt in admissions.TakeWaiting())
        {
            DecideFailure(attempt.Write, refusal(), ref hold);
        }
    }

    // Under the turn, for the publishing thread or a status request: looks up, in one query, every retry, forwarded write and
    // status request that waits. ID ownership starts before the lookup and lasts until
    // publication or a definite refusal (operation-retry-protocol.md).
    private async ValueTask<Hold> ResolveLookupsAsync(DurableStore store)
    {
        var hold = default(Hold);
        List<DurableAttempt> attempts;
        List<StatusLookup> statuses;
        lock (_writes)
        {
            attempts = store.Admissions.TakeWaiting();
            statuses = store.Admissions.TakeStatuses();
        }

        try
        {
            await store.ResolveAsync(attempts, statuses).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (_writes)
            {
                // Only a clock advance can fail here. No effect of these writes was dispatched.
                foreach (var attempt in attempts)
                {
                    DecideFailure(attempt.Write, store.LookupFailure(attempt, error), ref hold);
                }

                if (store.Ended)
                {
                    FaultStore(ref hold);
                }
                else
                {
                    StartReadyAndCommit(ref hold);
                }
            }

            return hold;
        }

        lock (_writes)
        {
            // A lookup that could not take the store back within the recovery wait ended it: nothing is
            // prepared for a store that has ended.
            if (store.Ended)
            {
                FaultStore(ref hold);
            }

            foreach (var attempt in attempts)
            {
                FinishAdmission(attempt, ref hold);
            }

            StartReadyAndCommit(ref hold);
        }

        return hold;
    }

    // Under Writes. Prepare every write without a receipt in lookup order
    // before forming a group. A retained terminal decision skips preparation.
    private void FinishAdmission(DurableAttempt attempt, ref Hold hold)
    {
        var write = attempt.Write;
        try
        {
            if (_lifecycle.Read().IsFaulted)
            {
                throw NotExecutedFailure.OfFault();
            }

            write.Token.ThrowIfCancellationRequested();
            if (attempt.Failure is { } failure)
            {
                throw failure;
            }

            if (attempt.Receipt is { } receipt)
            {
                attempt.CheckFingerprint(receipt.Admission.Fingerprint.Span);
                Replay(write, DurableOutcome.Decode(receipt, _clock.Leaderships), ref hold);
                return;
            }
        }
        catch (Exception error)
        {
            DecideFailure(write, error, ref hold);
            return;
        }

        write.State = default;
        Start(write, ref hold);
        if (write.State != PendingWriteStateEnum.Completed)
        {
            AddWaiter(write);
        }
    }

    private void Replay(PendingWrite write, OperationAnswer answer, ref Hold hold)
    {
        var submission = new WriteSubmission(write.Table, write.Kind, write.Key, Members: write.Members, Forwarded: write.Forwarded);
        if (answer.Failure(submission) is { } failure)
        {
            DecideFailure(write, failure, ref hold);
            return;
        }

        if (write.Updates.Count != answer.Updates.Count)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The stored command count does not match the request.");
        }

        if (write.Updates.Count != 0)
        {
            // A replay never reaches the first try, which makes and charges a record; the write keeps the decoded
            // one, which the budget does not hold, and answers the writes that join it from it (DurableAttempt).
            write.Updates = answer.Updates;
            if (write.Forwarded is null)
            {
                var updates = write.Members is { } members ? UpdateReplies.Of(members) : UpdateReplies.Of(write.Update);
                updates!.Apply(answer.Updates.Bits);
            }
        }

        if (write.Forwarded is { } forwarded)
        {
            forwarded.Replay(answer);

            // No publication wakes the senders for this reply.
            hold.Delivered = true;
        }

        DecideSuccess(write, answer.Result, ref hold);
    }

    // The receipts one call of the retirement removes, each call in a turn of its own so that the writes go on
    // between two of them. A group of writes adds at most CommitGroup.MaxOperations receipts in its turn, so a
    // removal that runs whenever a backlog is left keeps up with sustained writes.
    private const int ReceiptsPerRemoval = 1_000;

    // The local observer and a write see only confirmed generations, and rotate a due one before an ID is issued;
    // the child stream reads AdvertisedGeneration, which the master's own work rotates (RotateGenerationsAsync).
    public ValueTask<long> GenerationAsync(CancellationToken cancellationToken) =>
        _store is { RotationDue: true } store
            ? ConfirmTimeAsync(store, store.Now, cancellationToken)
            : ValueTask.FromResult(Generation);

    private ValueTask<long> ConfirmTimeAsync(DurableStore store, long observed, CancellationToken cancellationToken) =>
        InTurnAsync(store, async () =>
        {
            await store.AdvanceAsync(observed).ConfigureAwait(false);
            return store.Generation;
        }, cancellationToken);

    // The master's own work on its store until the close, each part on its own so that none holds up another: the
    // check of the leadership, the rotation of a due generation and the retirement of the expired ones
    // (docs/design/operation-retry-protocol.md, "Expiry, cleanup and crash ordering").
    public Task WatchStoreAsync() => Task.WhenAll(
        StartOwnWork(WatchLeadershipAsync),
        StartOwnWork(RotateGenerationsAsync),
        StartOwnWork(RetireGenerationsAsync));

    // Starts work that the master does for itself until its close, on its store or for its base. Nobody does that work
    // again, so a failure that ends it faults the master, unless the close has begun, and the close reports it.
    public Task StartOwnWork(Func<Task> work) => InstanceWorker.Start(async () =>
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Before the fault, one of whose steps can fail too.
            _keepFailure(exception);
            if (!_lifecycle.Read().IsClosed)
            {
                FaultStore(leavesTurn: false);
            }

            throw;
        }
    });

    // Rotates the generation when it is due, whatever the interval of the check of the leadership, and as soon as a store
    // that was away confirms, so the generation a child reads is one this master admits. The children learn it at once: a
    // child gives a new write the one it was told last, which a long absence leaves behind.
    private Task RotateGenerationsAsync() =>
        RepeatAsync(store => store.WaitForRotationAsync(), async closing =>
        {
            await GenerationAsync(closing).ConfigureAwait(false);
            _delivery.Wake();
        });

    // Once a generation duration, retires the expired generations and removes their receipts, however long that takes.
    private Task RetireGenerationsAsync() =>
        RepeatAsync(store => store.WaitForRetirementAsync(), RetireReceiptsAsync);

    // Runs the work after each wait until the close or a fault. A store that ended has faulted the master
    // (InTurnAsync); any other failure of the work, a turn not had in time or a store that refused, is tried again after
    // the next wait. A wait that fails ends it (StartOwnWork).
    private async Task RepeatAsync(Func<DurableStore, ValueTask<bool>> wait, Func<CancellationToken, Task> work)
    {
        var store = _store!;
        while (await wait(store).ConfigureAwait(false) && !_lifecycle.Read().IsFaulted)
        {
            try
            {
                await work(store.Closing).ConfigureAwait(false);
            }
            catch (Exception) when (store.Ended)
            {
                return;
            }
            catch (Exception)
            {
                // Tried again after the next wait.
            }
        }
    }

    // Marks the expired generations retired by a commit of its own, then removes their receipts, ReceiptsPerRemoval
    // at a time; the number removed.
    public async Task<int> RetireReceiptsAsync(CancellationToken cancellationToken)
    {
        var store = _store!;
        await InTurnAsync(store, async () =>
        {
            await store.MarkRetiredAsync().ConfigureAwait(false);
            return 0;
        }, cancellationToken).ConfigureAwait(false);

        var removed = 0;
        while (true)
        {
            var count = await InTurnAsync(store, () => store.RemoveRetiredAsync(ReceiptsPerRemoval), cancellationToken)
                .ConfigureAwait(false);
            removed += count;
            if (count < ReceiptsPerRemoval)
            {
                return removed;
            }
        }
    }

    // Runs work in a turn of the store. The token ends the wait for the turn and the caller's wait for the work, never
    // the work, which its attempts bound: a token that fires during a call ends the connection that holds the store. A
    // turn not had in time, or before a window ended in which the store did not confirm, gives Unavailable (StoreTurn).
    private async ValueTask<T> InTurnAsync<T>(DurableStore store, Func<ValueTask<T>> work, CancellationToken cancellationToken)
    {
        await store.EnterAsync(cancellationToken, endsWithWindow: true).ConfigureAwait(false);

        return await RunInTurnAsync(store, work).WaitOrLeaveAsync(cancellationToken).ConfigureAwait(false);
    }

    // Under the turn, which it leaves once the work has ended. The turn may be held through a recovery of the store,
    // which a write waits for; a failure that ended the store faults the master.
    private async Task<T> RunInTurnAsync<T>(DurableStore store, Func<ValueTask<T>> work)
    {
        var faults = false;
        try
        {
            if (_lifecycle.Read().IsFaulted)
            {
                throw InstanceLifecycle.FaultedRefusal();
            }

            return await work().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            faults = store.Ended;
            throw store.StorageFailure(exception, dispatched: false);
        }
        finally
        {
            if (faults)
            {
                FaultStore(leavesTurn: true);
            }
            else
            {
                store.Leave();
            }
        }
    }

    // With a slot, for a write made here: its new ID waits for the due generation to rotate. A refusal carries no ID.
    private async ValueTask<LatticeWriteResult> AdmitAfterRotationAsync(DurableStore store, WriteSubmission submission,
        long started, CloseBarrier.Scope scope, bool reserved, CancellationToken cancellationToken)
    {
        try
        {
            await GenerationAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception failure)
        {
            if (reserved)
            {
                store.Admissions.ReleaseReservation();
            }

            store.Admissions.Leave();
            return await RefuseBeforeAdmission(submission.Forwarded, scope, default, failure).ConfigureAwait(false);
        }

        ValueTask<LatticeWriteResult> outcome;
        try
        {
            outcome = AdmitDurableAsync(store, submission, default, started, default, scope, true, reserved, cancellationToken);
        }
        catch (Exception failure)
        {
            // The admission gave back its slot and its reserve.
            outcome = RefuseBeforeAdmission(submission.Forwarded, scope, default, failure);
        }

        submission = default;
        return await outcome.ConfigureAwait(false);
    }

    // For the receiver of a child, behind an uncharged reply: whether a forwarded request of the id is answered from
    // memory, without a wait. Only a MemoryOnly master holds its receipts there: a status request, and a write whose
    // receipt holds its outcome.
    public bool AnswersFromMemory(LatticeOperationId id, bool status) =>
        _store is null && (status || _receipts!.HoldsAnswer(id));

    public ValueTask<LatticeOperationStatus> StatusAsync(LatticeOperationId id, CancellationToken cancellationToken)
    {
        if (_store is null)
        {
            return ValueTask.FromResult(_receipts!.Status(id));
        }

        lock (_writes)
        {
            _lifecycle.Read().ThrowIfNotReady();
            // Nothing is durable before the group of an active attempt commits.
            if (_store.Admissions.Find(id) is not null)
            {
                return ValueTask.FromResult(new LatticeOperationStatus(LatticeOperationStateEnum.Unknown));
            }
        }

        return LookupReceiptAsync(_store, id, cancellationToken);
    }

    // A status request has one deadline, PersistenceAttemptTimeout, from its start to its answer, an expiry it
    // commits included. The deadline and the caller's token end the waits, never a call to the session (InTurnAsync).
    private async ValueTask<LatticeOperationStatus> LookupReceiptAsync(DurableStore store, LatticeOperationId id,
        CancellationToken cancellationToken)
    {
        using var scope = _barrier.Enter();
        var started = _operationTime.GetTimestamp();
        using var deadline = store.Deadline();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        var lookup = new StatusLookup(id);
        lock (_writes)
        {
            store.Admissions.Add(lookup);
        }

        try
        {
            await store.EnterAsync(linked.Token).ConfigureAwait(false);
            var status = await ReadStatusAsync(store, lookup).WaitOrLeaveAsync(linked.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return store.TimedOut(started) ? new LatticeOperationStatus(LatticeOperationStateEnum.Unknown) : status;
        }
        catch (Exception error) when (error is OperationCanceledException or LatticeException or IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
        }
        finally
        {
            lock (_writes)
            {
                store.Admissions.Remove(lookup);
            }
        }
    }

    // Under the turn, which it leaves: the answer of a status request, looked up with everything else that waits unless an
    // earlier turn has done it. It goes on when its caller has left, since the writes it looked up are not the caller's.
    private async Task<LatticeOperationStatus> ReadStatusAsync(DurableStore store, StatusLookup lookup)
    {
        var hold = default(Hold);
        try
        {
            if (!lookup.Taken && _lifecycle.Read().RefusalIfNotReady() is null)
            {
                hold = await ResolveLookupsAsync(store).ConfigureAwait(false);
            }

            if (lookup.Expired)
            {
                return new LatticeOperationStatus(LatticeOperationStateEnum.Expired);
            }

            return lookup.Receipt is { } receipt
                ? DurableOutcome.Decode(receipt, _clock.Leaderships).Status()
                : new LatticeOperationStatus(LatticeOperationStateEnum.Unknown);
        }
        finally
        {
            store.Leave();
            CarryOutDecisions(ref hold);
        }
    }
}
