using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // One session turn and one provider transaction: the admissions, effects and receipts of
    // the group commit together. The group owns its unpublished roots while the provider borrows
    // the encoded records. No other group can reserve an ID or publish until this turn installs
    // the confirmed counter, gives the group back after a definite failure or faults the instance. A
    // failure of another kind is recovered inside the store within the storage recovery wait (DurableStore).
    private async ValueTask<Hold> CommitDurableAsync(DurableStore store)
    {
        var hold = default(Hold);
        lock (_writes)
        {
            var formed = FormGroup(ref hold);

            // A withdrawal detaches its dependents from their queues. Start
            // them before unlocking so cancellation always finds a valid owner.
            StartReadyAndCommit(ref hold);
            if (!formed)
            {
                return hold;
            }
        }

        var decisions = new LatticePersistenceDecision[_group.Writes.Count];
        var dispatched = false;

        // Set once the store confirmed the group: a failure after it, in publication, is never definite.
        var committed = false;
        try
        {
            while (true)
            {
                AdmissionState state;
                long lastRoot;
                ulong expected;
                long? advance;
                lock (_writes)
                {
                    if (_lifecycle.Read().IsFaulted)
                    {
                        throw InstanceLifecycle.FaultedRefusal();
                    }

                    state = store.Candidate();
                    var countBefore = _group.Writes.Count;
                    advance = WithdrawBeforeHandoff(store, state, ref hold);
                    if (countBefore != _group.Writes.Count)
                    {
                        StartReadyAndCommit(ref hold);
                    }

                    lastRoot = store.LastRootId;
                    expected = _clock.Sequence;
                    if (advance is null)
                    {
                        EncodeGroup(store, state, decisions, ref lastRoot, ref expected, ref hold);
                        if (hold.HasReady)
                        {
                            StartReadyAndCommit(ref hold);
                        }
                    }

                    if (_lifecycle.Read().IsFaulted)
                    {
                        throw InstanceLifecycle.FaultedRefusal();
                    }
                }

                // Only the confirmed clock floor can justify an expiry. A failed
                // advance leaves the ID usable after a UTC correction.
                if (advance is { } floor)
                {
                    await store.AdvanceAsync(floor, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                var count = _group.Writes.Count;
                if (count != 0)
                {
                    dispatched = true;
                    var confirmed = await store.CommitAsync(state, lastRoot, decisions.AsMemory(0, count), CancellationToken.None)
                        .ConfigureAwait(false);
                    committed = true;
                    if (confirmed != expected)
                    {
                        throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
                            "The provider confirmed an unexpected journal position.");
                    }
                }

                var wake = false;
                lock (_writes)
                {
                    if (_lifecycle.Read().IsFaulted)
                    {
                        FailDispatched(0, null, ref hold);
                    }
                    else
                    {
                        store.LastRootId = lastRoot;
                        wake = RecordUnsaved(store, decisions.AsSpan(0, count));
                        PublishGroup(_clock.Sequence + 1, ref hold);
                    }

                    StartReadyAndCommit(ref hold);
                }

                if (wake)
                {
                    store.Unsaved.Wake();
                }

                return hold;
            }
        }
        catch (Exception error)
        {
            lock (_writes)
            {
                // A definite failure while the store still leads changed nothing: the group gives back what
                // it took, as a write withdrawn before dispatch does, and the master goes on.
                var definite = !committed && !store.Ended && !_lifecycle.Read().IsFaulted && DurableStore.Definite(error);
                _groupPending = false;
                foreach (var prepared in _group.Writes)
                {
                    if (definite || !_lifecycle.Read().RetirementUncertain)
                    {
                        _changes.Release(prepared.Changes);
                    }

                    DecideFailure(prepared.Write, DurableStore.StorageFailure(error, dispatched), ref hold);
                }

                _group.Clear();
                if (definite)
                {
                    StartReadyAndCommit(ref hold);
                }
                else
                {
                    FaultStore(ref hold);
                }
            }

            return hold;
        }
        finally
        {
            ReleaseDecisions(decisions);
        }
    }

    // Under the lock, after WithdrawBeforeHandoff: every operation's generation is open in the state.
    private void EncodeGroup(DurableStore store, AdmissionState state, LatticePersistenceDecision[] decisions,
        ref long lastRoot, ref ulong sequence, ref Hold hold)
    {
        var deletes = 0;
        for (var index = 0; index < _group.Writes.Count;)
        {
            var prepared = _group.Writes[index];
            var write = prepared.Write;
            var attempt = store.Admissions.Find(write.OperationId)!;
            try
            {
                if (write.Failure is not null)
                {
                    decisions[index] = new(Admit(attempt), DurableOutcome.Encode(attempt.Answer()), null);
                }
                else
                {
                    var result = new LatticeWriteResult(default, prepared.ChangesEntity);
                    var answer = new OperationAnswer(result, write.Updates, default, null, null);
                    var outcome = DurableOutcome.Encode(answer);
                    var next = checked(sequence + 1);
                    var withDeletes = deletes + DeletesOf(prepared);
                    store.Unsaved.Reserve(withDeletes);
                    var effects = Journal.Encode(prepared, write.OperationId, next, store.SchemaVersion, store.Arena,
                        store.Roots, ref lastRoot);
                    deletes = withDeletes;
                    decisions[index] = new(Admit(attempt), outcome, effects);
                    sequence = next;
                }

                index++;
            }
            catch (Exception error) when (error is BudgetRefusedException or OverflowException)
            {
                var failure = error is BudgetRefusedException budget
                    ? WriteRejection.Of(budget.Limit)
                    : new LatticeException(LatticeErrorEnum.Unavailable, "The durable counter has been exhausted.", error);
                WithdrawDecision(index, failure, ref hold);
            }
        }

        // From here a repeat that arrives after expiry is refused instead of joining.
        LatticePersistenceAdmission Admit(DurableAttempt attempt)
        {
            var admission = state.Admit(attempt.Identity);
            attempt.Expires = admission.ExpiresAt.UtcTicks;
            return admission;
        }
    }

    private static int DeletesOf(PreparedWrite prepared)
    {
        var deletes = 0;
        foreach (ref readonly var change in prepared.Changes)
        {
            if (change.Kind == ChangeKindEnum.Delete)
            {
                deletes++;
            }
        }

        return deletes;
    }

    // Under the lock, before the group publishes: the stored root IDs of the roots its successes delete, in
    // the room EncodeGroup reserved, and its journal bytes. True when the checkpoint is to be woken.
    private bool RecordUnsaved(DurableStore store, ReadOnlySpan<LatticePersistenceDecision> decisions)
    {
        var bytes = 0L;
        foreach (var decision in decisions)
        {
            bytes += decision.Effects?.Length ?? 0;
        }

        foreach (var prepared in _group.Writes)
        {
            if (prepared.Write.Failure is not null)
            {
                continue;
            }

            foreach (ref readonly var change in prepared.Changes)
            {
                if (change.Kind == ChangeKindEnum.Delete)
                {
                    store.Unsaved.Record(store.Roots.Entry(change.Handle).StoredRootId);
                }
            }
        }

        return store.Unsaved.Published(bytes);
    }

    // A generation the confirmed state refuses is expired now. One that only the
    // newer clock refuses needs that clock committed first.
    private long? WithdrawBeforeHandoff(DurableStore store, AdmissionState state, ref Hold hold)
    {
        long? advance = null;
        for (var index = _group.Writes.Count - 1; index >= 0; index--)
        {
            var write = _group.Writes[index].Write;
            var generation = write.OperationId.Generation;
            if (!store.Accepts(generation))
            {
                WithdrawDecision(index, OperationReceipts.Expired(write.OperationId), ref hold);
            }
            else if (!state.Accepts(generation))
            {
                advance = state.Floor;
            }
            else if (write.Token.IsCancellationRequested)
            {
                WithdrawDecision(index, new OperationCanceledException(write.Token), ref hold);
            }
        }

        return advance;
    }

    private void WithdrawDecision(int index, Exception failure, ref Hold hold)
    {
        var prepared = _group.Writes[index];
        _group.RemoveAt(index);
        _changes.Release(prepared.Changes);
        DecideFailure(prepared.Write, failure, ref hold);
    }

    private static void ReleaseDecisions(LatticePersistenceDecision[] decisions)
    {
        foreach (var decision in decisions)
        {
            if (decision.Effects is { } effects)
            {
                Journal.Release(effects);
            }
        }

        Array.Clear(decisions);
    }
}
