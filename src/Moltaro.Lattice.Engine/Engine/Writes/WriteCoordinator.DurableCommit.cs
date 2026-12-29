using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // One session turn and one provider transaction: the admissions, effects and receipts of
    // the group commit together. The group owns its unpublished roots while the provider borrows
    // the encoded records. No other group can reserve an ID or publish until this turn installs
    // the confirmed counter, gives the group back after a definite failure or faults the instance. A
    // failure of another kind is recovered inside the store within its window (DurableStore), and a group that may be in a
    // store that does not confirm is settled here, in as many windows as it takes (SettleAsync).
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
        var count = 0;
        var lastRoot = 0L;
        var dispatched = false;

        // Set once the store confirmed the group: a failure after it, in publication, is never definite.
        var committed = false;
        try
        {
            AdmissionState state;
            ulong expected;
            lock (_writes)
            {
                if (_lifecycle.Read().IsFaulted)
                {
                    throw InstanceLifecycle.FaultedRefusal();
                }

                state = store.Candidate();
                var countBefore = _group.Writes.Count;
                WithdrawCancelledBeforeHandoff(ref hold);
                if (countBefore != _group.Writes.Count)
                {
                    StartReadyAndCommit(ref hold);
                }

                lastRoot = store.LastRootId;
                expected = _clock.Sequence;
                EncodeGroup(store, state, decisions, ref lastRoot, ref expected, ref hold);
                if (hold.HasReady)
                {
                    StartReadyAndCommit(ref hold);
                }

                if (_lifecycle.Read().IsFaulted)
                {
                    throw InstanceLifecycle.FaultedRefusal();
                }
            }

            count = _group.Writes.Count;
            if (count != 0)
            {
                dispatched = true;
                var confirmed = await store.CommitAsync(state, lastRoot, decisions.AsMemory(0, count))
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
                    wake = PublishConfirmed(store, lastRoot, decisions.AsSpan(0, count), ref hold);
                }

                StartReadyAndCommit(ref hold);
            }

            if (wake)
            {
                store.Unsaved.Wake();
            }

            return hold;
        }
        catch (UnsettledGroupException unsettled)
        {
            // What was withdrawn before the group was sent does not wait for it.
            CarryOutDecisions(ref hold);
            await SettleAsync(store, unsettled, lastRoot, decisions.AsMemory(0, count)).ConfigureAwait(false);
            return default;
        }
        catch (Exception error)
        {
            FailGroup(store, error, dispatched, committed, ref hold);
            return hold;
        }
        finally
        {
            ReleaseDecisions(decisions);
        }
    }

    // Under the lock, for a group the store holds: publishes it. True when the checkpoint is to be woken.
    private bool PublishConfirmed(DurableStore store, long lastRoot, ReadOnlySpan<LatticePersistenceDecision> decisions, ref Hold hold)
    {
        store.LastRootId = lastRoot;
        var wake = RecordUnsaved(store, decisions);
        PublishGroup(_clock.Sequence + 1, ref hold);
        return wake;
    }

    // A definite failure while the store still leads changed nothing: the group gives back what it took, as a write
    // withdrawn before dispatch does, and the master goes on. Any other one faults the master.
    private void FailGroup(DurableStore store, Exception error, bool dispatched, bool committed, ref Hold hold)
    {
        lock (_writes)
        {
            var definite = !committed && !store.Ended && !_lifecycle.Read().IsFaulted && DurableStore.Definite(error);
            EndUnpublished(() => store.StorageFailure(error, dispatched), definite, ref hold);
        }
    }

    // Under the lock: the group ends without a publication, each write with a failure of its own. definite: nothing of it
    // is in the store, and the master goes on; otherwise the master faults.
    private void EndUnpublished(Func<Exception> failure, bool definite, ref Hold hold)
    {
        _groupPending = false;
        foreach (var prepared in _group.Writes)
        {
            if (definite || !_lifecycle.Read().RetirementUncertain)
            {
                GiveBack(prepared);
            }

            DecideFailure(prepared.Write, failure(), ref hold);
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

    // Under the lock, after WithdrawCancelledBeforeHandoff. What the entries hold was reserved when each write was prepared
    // (Journal.Encode), so only an exhausted counter, an entry not as long as its preparation measured, or a generation
    // the state has let go (AdmissionState.Admit) withdraws a write here; the admission comes first, so that a write it
    // refuses has encoded nothing.
    private void EncodeGroup(DurableStore store, AdmissionState state, LatticePersistenceDecision[] decisions,
        ref long lastRoot, ref ulong sequence, ref Hold hold)
    {
        for (var index = 0; index < _group.Writes.Count;)
        {
            var prepared = _group.Writes[index];
            var write = prepared.Write;
            var attempt = store.Admissions.Find(write.OperationId)!;
            try
            {
                var admission = Admit(attempt);
                if (write.Failure is not null)
                {
                    decisions[index] = new(admission, DurableOutcome.Encode(attempt.Answer()), null);
                }
                else
                {
                    var result = new LatticeWriteResult(default, prepared.ChangesEntity);
                    var answer = new OperationAnswer(result, write.Updates, default, null, null);
                    var outcome = DurableOutcome.Encode(answer);
                    var next = checked(sequence + 1);
                    var effects = Journal.Encode(prepared, write.OperationId, next, _clock.Leaderships.Current,
                        store.SchemaVersion, store.Arena, store.Roots, ref lastRoot);
                    decisions[index] = new(admission, outcome, effects);
                    sequence = next;
                }

                index++;
            }
            catch (OverflowException error)
            {
                var failure = new LatticeException(LatticeErrorEnum.Unavailable, "The durable counter has been exhausted.", error);
                WithdrawDecision(index, failure, ref hold);
            }
            catch (LatticeException failure)
            {
                // A defect of the encoding of this write (Journal.Encode), or its generation let go (AdmissionState.Admit).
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

    // Under the lock, before the group publishes: the stored root IDs of the roots its successes delete, each
    // with the position of its entry, which follows the last published one for each success in turn, and its
    // journal bytes. True when the checkpoint is to be woken.
    private bool RecordUnsaved(DurableStore store, ReadOnlySpan<LatticePersistenceDecision> decisions)
    {
        var bytes = 0L;
        foreach (var decision in decisions)
        {
            bytes += decision.Effects?.Length ?? 0;
        }

        var position = _clock.Sequence;
        foreach (var prepared in _group.Writes)
        {
            if (prepared.Write.Failure is not null)
            {
                continue;
            }

            position++;
            foreach (ref readonly var change in prepared.Changes)
            {
                if (change.Kind == ChangeKindEnum.Delete)
                {
                    store.Unsaved.Record(store.Roots.Entry(change.Handle).StoredRootId, position);
                }
            }
        }

        return store.Unsaved.Published(bytes);
    }

    // Under the lock: a write whose token was cancelled before its handoff is withdrawn. An admitted write never expires
    // before its outcome: the state keeps the range of its generation while it is active (AdmissionState.Advance).
    private void WithdrawCancelledBeforeHandoff(ref Hold hold)
    {
        for (var index = _group.Writes.Count - 1; index >= 0; index--)
        {
            var write = _group.Writes[index].Write;
            if (write.Token.IsCancellationRequested)
            {
                WithdrawDecision(index, new OperationCanceledException(write.Token), ref hold);
            }
        }
    }

    private void WithdrawDecision(int index, Exception failure, ref Hold hold)
    {
        var prepared = _group.Writes[index];
        _group.RemoveAt(index);
        GiveBack(prepared);
        DecideFailure(prepared.Write, failure, ref hold);
    }

    private void ReleaseDecisions(LatticePersistenceDecision[] decisions)
    {
        foreach (var decision in decisions)
        {
            if (decision.Effects is { } effects)
            {
                Journal.Release(effects, _budget);
            }
        }

        Array.Clear(decisions);
    }
}
