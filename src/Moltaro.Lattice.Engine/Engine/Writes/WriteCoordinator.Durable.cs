using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // Attach once after replay and before listening. Writes protects the
    // active attempts and the dispatch flag. Leave the session before
    // notifying callers, including one with a custom dispatcher.
    private DurableStore? _store;
    private bool _running;

    public void Attach(DurableStore store) => _store = store;

    private ValueTask<LatticeWriteResult> AdmitDurableAsync(DurableStore store, in WriteSubmission submission,
        LatticeOperationId id, long started, LatticeSession? session, CloseBarrier.Scope scope,
        bool waited, bool reserved, CancellationToken cancellationToken)
    {
        var admissions = store.Admissions;
        var entered = waited || admissions.TryEnter();
        var hold = default(Hold);
        PendingWrite? write = null;
        ValueTask<OperationAnswer>? duplicate = null;
        var join = false;
        var waitForDelete = false;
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
                    return WaitForCapacityAsync(store, submission, id, started, session, scope, false, cancellationToken);
                }
            }

            var operation = Identity(submission, id);
            lock (_writes)
            {
                CheckDurableAdmission(waited, cancellationToken);
                if (admissions.Find(id) is { } existing)
                {
                    var now = store.Now;
                    if (existing.Expires != 0 && existing.Expires <= now)
                    {
                        return RejectExpiredAsync(store, now, id, submission.Forwarded, scope, cancellationToken);
                    }

                    join = existing.CanJoin(operation);
                    duplicate = existing.Join();
                }
                else if (entered)
                {
                    write = StartAdmission(store, submission, session, scope, operation, reserved, ref hold, cancellationToken);
                    // Either the active attempt or the wait for the single
                    // delete reserve now owns the slot.
                    waitForDelete = write is null;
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

        if (duplicate is { } answer)
        {
            return join
                ? ReplayAsync(answer, submission, id, started, session, scope, cancellationToken)
                : WaitForLookupAsync(answer, submission, id, session, scope, started, cancellationToken);
        }

        if (write is null)
        {
            // The active ID may have settled while we checked the fingerprint.
            return WaitForCapacityAsync(store, submission, id, started, session, scope, waitForDelete, cancellationToken);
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
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The master closed before durable admission.");
        }

        if (state.IsFaulted)
        {
            throw InstanceLifecycle.FaultedRefusal();
        }

        if (cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    // Under Writes. A single delete whose estimate the budget refuses here waits for the separate delete
    // reserve instead. Any other write reserves its estimate at its first try, and a refusal goes to the
    // resolution, as on a MemoryOnly master (MemoryRefusal). A fresh ID has no receipt to read, so its write
    // starts now; the commit of its group is its durable admission.
    private PendingWrite? StartAdmission(DurableStore store, in WriteSubmission submission, LatticeSession? session,
        CloseBarrier.Scope scope, OperationIdentity operation, bool reserved, ref Hold hold, CancellationToken cancellationToken)
    {
        // The record of the outcomes of the commands of an update is made with the estimate (TryReserveEstimate).
        var write = new PendingWrite(this);
        write.Begin(submission, operation.Id, new UpdateBitmap(submission.CommandCount(), null), session, cancellationToken, ++_admitted);
        if (submission.IsDelete && !reserved && !TryReserveEstimate(write))
        {
            return null;
        }

        var lookup = submission.Forwarded is not null || session?.RetryOperationId is not null;
        write.HoldScope(ref scope);
        store.Admissions.Add(new DurableAttempt(write, operation, lookup), reserved);
        _queued++;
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
        WriteSubmission submission, LatticeOperationId id, LatticeSession? session, CloseBarrier.Scope scope,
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

        var outcome = Identify(submission, id, started, false, session, scope, cancellationToken);
        submission = default;
        return await outcome.ConfigureAwait(false);
    }

    private async ValueTask<LatticeWriteResult> WaitForCapacityAsync(DurableStore store, WriteSubmission submission,
        LatticeOperationId id, long started, LatticeSession? session, CloseBarrier.Scope scope, bool delete,
        CancellationToken cancellationToken)
    {
        ValueTask<LatticeWriteResult> outcome;
        try
        {
            try
            {
                await store.Admissions.ReserveAsync(delete, started, _admissionTimeout, submission.Forwarded?.Deadline, cancellationToken).ConfigureAwait(false);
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

            outcome = AdmitDurableAsync(store, submission, id, started, session, scope, true, delete, cancellationToken);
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

    private async Task RunDurableAsync()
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
                using (var deadline = store.TurnDeadline())
                {
                    await store.EnterAsync(deadline.Token).ConfigureAwait(false);
                }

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
    // can and faults otherwise (DurableStore.CheckLeadershipAsync). Then rotates and retires the generations
    // (MaintainGenerationsAsync). Ends with the close or the fault.
    public async Task WatchLeadershipAsync()
    {
        var store = _store!;
        while (await store.WaitForCheckAsync().ConfigureAwait(false) && !_lifecycle.Read().IsFaulted)
        {
            try
            {
                await store.CheckLeadershipAsync().ConfigureAwait(false);
                await MaintainGenerationsAsync().ConfigureAwait(false);
            }
            catch (Exception) when (store.Ended)
            {
                // A close that ended the wait leaves nothing to fault.
                if (_lifecycle.Read().IsClosed)
                {
                    return;
                }

                var hold = default(Hold);
                lock (_writes)
                {
                    FaultStore(ref hold);
                }

                CarryOutDecisions(ref hold);
                return;
            }
            catch (Exception)
            {
                // The close, a turn not had within its deadline or a store that refused: the next check tries again.
            }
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

    private void RejectAdmissions(ref Hold hold)
    {
        if (_store?.Admissions is not { HasWaiting: true } admissions)
        {
            return;
        }

        foreach (var attempt in admissions.TakeWaiting())
        {
            DecideFailure(attempt.Write, InstanceLifecycle.FaultedRefusal(), ref hold);
        }
    }
}
