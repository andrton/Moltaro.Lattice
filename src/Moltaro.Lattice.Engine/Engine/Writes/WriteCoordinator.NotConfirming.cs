using Moltaro.Lattice.Engine.Writes.Calls;

namespace Moltaro.Lattice.Engine.Writes;

// What a Durable master does while its store answers and does not confirm (docs/design/milestone-1-engine-contract.md, "How
// a failure of the store ends"): it stays Ready, refuses what waits and settles what it has sent.
internal sealed partial class WriteCoordinator
{
    // Under the turn, when a window ended in which the store did not confirm: every write that waits is refused, whatever
    // it waits for, and never runs. Not a write that was sent, one that the work of this turn looks up, which ends with it,
    // a repeat that joined another call, or a write inside OperationSubmitting, which waits for nothing.
    public void RefuseWaiting(Exception answer)
    {
        Exception Refusal() => NotConfirmingFailure.OfNewCall(answer);

        // The calls that hold no place yet; the turn refuses those that wait for a transaction of the master's own.
        _store!.Admissions.RefuseWaiting(answer);

        var hold = default(Hold);
        lock (_writes)
        {
            RejectUndispatched(Refusal, () => NotConfirmingFailure.OfRepeat(answer), giveBack: true, ref hold);
            _memory.RefuseWaitingForReads(Refusal());

            // What the refusals made ready waited as well.
            while (hold.TakeReady() is { } ready)
            {
                DecideFailure(ready, Refusal(), ref hold);
            }
        }

        CarryOutDecisions(ref hold);
    }

    // Under the turn, for a group that may be in the store when a window ended and the store did not confirm. Its callers
    // are told once that the outcome is unknown. The turn is then held window after window until the group is settled, so
    // nothing else of this master is sent before: a group in the store is published in its place, one that is not is given
    // back, and it is never sent again. What is prepared behind it is prepared on the published state, waits for the turn
    // and is refused at the end of each window.
    private async ValueTask SettleAsync(DurableStore store, UnsettledGroupException unsettled, long lastNumber, LentDecisions decisions)
    {
        ToldGroup? told = null;
        var hold = default(Hold);
        var wake = false;
        try
        {
            lock (_writes)
            {
                told = new ToldGroup(_group.Writes, store.Arena.Budget, unsettled.InnerException, _uncertainJoin, BeforeToldRefusal);
            }

            told.Tell(BeforeToldAnswer);
            bool? holds;
            do
            {
                holds = await store.SettleAsync(unsettled).ConfigureAwait(false);
            }
            while (holds is null && !_lifecycle.Read().IsFaulted);

            lock (_writes)
            {
                if (_lifecycle.Read().IsFaulted)
                {
                    FailDispatched(0, null, ref hold);
                    StartReadyAndCommit(ref hold);
                }
                else if (holds == true)
                {
                    wake = PublishConfirmed(store, lastNumber, decisions, ref hold);
                    StartReadyAndCommit(ref hold);
                }
                else
                {
                    EndUnpublished(NotConfirmingFailure.OfAbsentWrite, definite: true, ref hold);
                }
            }
        }
        catch (Exception error)
        {
            lock (_writes)
            {
                EndUnpublished(() => store.StorageFailure(error, dispatched: true), definite: false, ref hold);
            }
        }

        if (wake)
        {
            store.Unsaved.Wake();
        }

        // Without a told group every caller has its answer with the outcome of its write.
        told?.TakeFrom(ref hold.Ended);
        CarryOutDecisions(ref hold);
        told?.LetGo();
    }
}
