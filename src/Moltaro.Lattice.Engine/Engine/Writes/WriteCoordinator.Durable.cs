using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Replication.Forwarding;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // Attach once after replay and before listening. Writes protects the queue,
    // the active ID table and the dispatch flag. A worker takes one bounded
    // admission or decision group per session turn. Only after leaving the
    // session does it notify callers, including a caller with a custom dispatcher.
    private DurableStore? _store;
    private WriteQueue _admissions;
    private bool _running;

    public void Attach(DurableStore store) => _store = store;

    private ValueTask<LatticeWriteResult> QueueDurable(in WriteSubmission submission, LatticeSession? session,
        CloseBarrier.Scope scope, OperationIdentity operation, long started,
        out ValueTask<OperationAnswer>? duplicate, CancellationToken cancellationToken, bool reserved = false)
    {
        if (operation.Id.History != _clock.History)
        {
            throw PositionClock.OtherHistory();
        }

        var hold = default(Hold);
        var store = _store!;
        PendingWrite write;
        lock (_writes)
        {
            if (_lifecycle.Read().IsFaulted)
            {
                throw InstanceLifecycle.FaultedRefusal();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (store.Admissions.Find(operation.Id) is { } existing)
            {
                var now = store.Now;
                var expired = existing.Expires != 0 && existing.Expires <= now;
                if (!expired && existing.CanJoin(operation))
                {
                    duplicate = existing.Join();
                    return default;
                }

                duplicate = null;
                if (reserved)
                {
                    store.Admissions.ReleaseReservation();
                }

                if (expired)
                {
                    return RejectExpiredAsync(store, now, operation.Id, submission.Forwarded, scope, cancellationToken);
                }

                return WaitForLookupAsync(existing.Join(), submission, operation.Id, session, scope,
                    started, cancellationToken);
            }

            duplicate = null;
            var count = submission.CommandCount();
            var updates = count == 0 ? default : new UpdateBitmap(count,
                _budget.Allocate<byte>(UpdateOutcome.BitmapLength(count)));
            write = new PendingWrite(this);
            write.Begin(submission, operation.Id, updates, session, cancellationToken, ++_admitted);
            try
            {
                if (!reserved && !TryReserveEstimate(write))
                {
                    throw new BudgetRefusedException(LatticeLimitEnum.Memory);
                }

                var lookup = submission.Forwarded is not null || session?.RetryOperationId is not null;
                store.Admissions.Add(new DurableAttempt(write, operation, lookup), reserved);
            }
            catch (BudgetRefusedException)
            {
                _budget.Release(write.Estimate);
                if (updates.Bits is { } bits)
                {
                    _budget.Release(bits);
                }

                if (!submission.IsDelete)
                {
                    throw;
                }

                return WaitForDeleteAsync(submission, operation, session, scope, started, cancellationToken);
            }

            write.HoldScope(ref scope);
            write.State = PendingWriteStateEnum.AwaitingAdmission;
            _admissions.Append(write);
            _queued++;
            ScheduleDurable(ref hold);
        }

        CarryOutDecisions(ref hold);
        return WaitForOutcome(write, resolveHere: false);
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
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            return await RefuseBeforeAdmission(submission.Forwarded, scope, id, failure).ConfigureAwait(false);
        }

        var outcome = Identify(submission, id, started, false, session, scope, cancellationToken);
        submission = default;
        return await outcome.ConfigureAwait(false);
    }

    private async ValueTask<LatticeWriteResult> WaitForDeleteAsync(WriteSubmission submission,
        OperationIdentity operation, LatticeSession? session, CloseBarrier.Scope scope, long started,
        CancellationToken cancellationToken)
    {
        // QueueDurable can start this wait under Writes. Leave the submitting
        // thread even if the single-delete slot happens to be free.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var admissions = _store!.Admissions;
        var reserved = false;
        ValueTask<LatticeWriteResult> outcome;
        try
        {
            await admissions.ReserveAsync(started, _admissionTimeout, cancellationToken).ConfigureAwait(false);
            reserved = true;
            outcome = QueueDurable(submission, session, scope, operation, started, out var duplicate,
                cancellationToken, reserved: true);
            if (duplicate is { } replay)
            {
                admissions.ReleaseReservation();
                reserved = false;
                outcome = ReplayAsync(replay, submission, operation.Id, started, session, scope, cancellationToken);
            }
        }
        catch (Exception failure)
        {
            if (reserved)
            {
                admissions.ReleaseReservation();
            }

            outcome = RefuseBeforeAdmission(submission.Forwarded, scope, operation.Id, failure);
        }

        submission = default;
        return await outcome.ConfigureAwait(false);
    }

    private void ScheduleDurable(ref Hold hold)
    {
        if (!_running && (!_admissions.IsEmpty || !_prepared.IsEmpty))
        {
            _running = true;
            hold.StartDurable = true;
        }
    }

    private async Task RunDurableAsync()
    {
        var store = _store!;
        while (true)
        {
            lock (_writes)
            {
                if (_admissions.IsEmpty && _prepared.IsEmpty)
                {
                    _running = false;
                    return;
                }
            }

            var hold = default(Hold);
            try
            {
                using (var deadline = store.Deadline())
                {
                    await store.EnterAsync(deadline.Token).ConfigureAwait(false);
                }

                try
                {
                    bool commit;
                    lock (_writes)
                    {
                        // Withdrawal may have emptied both queues while this
                        // worker waited behind a lookup or generation change.
                        if (_admissions.IsEmpty && _prepared.IsEmpty)
                        {
                            _running = false;
                            return;
                        }

                        commit = !_prepared.IsEmpty;
                    }

                    hold = commit
                        ? await CommitDurableAsync(store).ConfigureAwait(false)
                        : await AdmitGroupAsync(store).ConfigureAwait(false);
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

                    if (!_admissions.IsEmpty || !_prepared.IsEmpty)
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
        while (_admissions.TakeFirst() is { } waiting)
        {
            DecideFailure(waiting, InstanceLifecycle.FaultedRefusal(), ref hold);
        }
    }
}
