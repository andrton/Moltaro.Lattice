using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // One session turn. The group owns its unpublished roots while the provider
    // borrows the encoded records. No other group can reserve an ID or publish
    // until this turn installs the confirmed counter or faults the instance.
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
        try
        {
            while (true)
            {
                long lastRoot;
                ulong expected;
                long? advance;
                bool withdrawn;
                lock (_writes)
                {
                    if (_lifecycle.Read().IsFaulted)
                    {
                        throw InstanceLifecycle.FaultedRefusal();
                    }

                    lastRoot = store.LastRootId;
                    expected = _clock.Sequence;
                    EncodeGroup(store, decisions, ref lastRoot, ref expected, ref hold);
                    if (hold.HasReady)
                    {
                        StartReadyAndCommit(ref hold);
                        if (_lifecycle.Read().IsFaulted)
                        {
                            throw InstanceLifecycle.FaultedRefusal();
                        }
                    }

                    var countBefore = _group.Writes.Count;
                    advance = WithdrawBeforeHandoff(store, ref hold);
                    withdrawn = countBefore != _group.Writes.Count;
                    if (withdrawn)
                    {
                        StartReadyAndCommit(ref hold);
                    }
                }

                // An excluded write can change every later sequence or stored ID.
                // Resolve expiry before withdrawing the write. A failed clock
                // transition leaves its admission usable after a UTC correction.
                if (withdrawn || advance.HasValue)
                {
                    ReleaseDecisions(decisions);
                    if (advance is { } floor)
                    {
                        using var deadline = store.Deadline();
                        await store.AdvanceAsync(floor, deadline.Token).ConfigureAwait(false);
                    }

                    continue;
                }

                var count = _group.Writes.Count;
                if (count != 0)
                {
                    using var deadline = store.Deadline();
                    dispatched = true;
                    var committed = await store.CommitAsync(lastRoot, decisions.AsMemory(0, count), deadline.Token)
                        .ConfigureAwait(false);
                    if (committed != expected)
                    {
                        throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome,
                            "The provider confirmed an unexpected journal position.");
                    }
                }

                lock (_writes)
                {
                    if (_lifecycle.Read().IsFaulted)
                    {
                        FailDispatched(0, null, ref hold);
                    }
                    else
                    {
                        store.LastRootId = lastRoot;
                        PublishGroup(_clock.Sequence + 1, ref hold);
                    }

                    StartReadyAndCommit(ref hold);
                }

                return hold;
            }
        }
        catch (Exception error)
        {
            lock (_writes)
            {
                _groupPending = false;
                foreach (var prepared in _group.Writes)
                {
                    if (!_lifecycle.Read().RetirementUncertain)
                    {
                        _changes.Release(prepared.Changes);
                    }

                    DecideFailure(prepared.Write, DurableStore.StorageFailure(error, dispatched), ref hold);
                }

                _group.Clear();
                FaultStore(ref hold);
            }

            return hold;
        }
        finally
        {
            ReleaseDecisions(decisions);
        }
    }

    private void EncodeGroup(DurableStore store, LatticePersistenceDecision[] decisions, ref long lastRoot,
        ref ulong sequence, ref Hold hold)
    {
        for (var index = 0; index < _group.Writes.Count;)
        {
            var prepared = _group.Writes[index];
            var write = prepared.Write;
            var id = write.OperationId;
            try
            {
                if (write.Failure is not null)
                {
                    var rejection = store.Admissions.Find(id)!.Answer();
                    decisions[index] = new(default, DurableOutcome.Encode(rejection), null);
                }
                else
                {
                    var result = new LatticeWriteResult(default, prepared.ChangesEntity);
                    var answer = new OperationAnswer(result, write.Updates, default, null, null);
                    var outcome = DurableOutcome.Encode(answer);
                    var next = checked(sequence + 1);
                    var effects = Journal.Encode(prepared, id, next, store.SchemaVersion, store.Arena, store.Roots, ref lastRoot);
                    decisions[index] = new(default, outcome, effects);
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
    }

    private long? WithdrawBeforeHandoff(DurableStore store, ref Hold hold)
    {
        var now = store.Now;
        long? advance = null;
        for (var index = _group.Writes.Count - 1; index >= 0; index--)
        {
            var write = _group.Writes[index].Write;
            var expires = store.Admissions.Find(write.OperationId)!.Expires;
            if (expires <= store.Floor)
            {
                WithdrawDecision(index, OperationReceipts.Expired(write.OperationId), ref hold);
            }
            else if (expires <= now)
            {
                advance = now;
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
