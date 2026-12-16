using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // One session turn. ID ownership starts before the lookup and lasts until
    // publication or a definite refusal (operation-retry-protocol.md).
    private async ValueTask<Hold> ResolveLookupsAsync(DurableStore store)
    {
        var hold = default(Hold);
        List<DurableAttempt> attempts;
        lock (_writes)
        {
            attempts = store.Admissions.TakeWaiting();
        }

        try
        {
            await store.ResolveAsync(attempts).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (_writes)
            {
                // Only a clock advance can fail here. No effect of these writes was dispatched.
                foreach (var attempt in attempts)
                {
                    DecideFailure(attempt.Write, DurableStore.StorageFailure(error, dispatched: false), ref hold);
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
                throw InstanceLifecycle.FaultedRefusal();
            }

            write.Token.ThrowIfCancellationRequested();
            if (attempt.Failure is { } failure)
            {
                throw failure;
            }

            if (attempt.Receipt is { } receipt)
            {
                attempt.CheckFingerprint(receipt.Admission.Fingerprint.Span);
                Replay(write, DurableOutcome.Decode(receipt), ref hold);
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
            // The record of the outcomes is made at the first try of a write, which a replay does not reach; the
            // attempt answers the writes that join it from this record (DurableAttempt).
            if (write.Updates.Bits is null && !TryMakeUpdates(write))
            {
                DecideFailure(write, WriteRejection.Of(LatticeLimitEnum.Memory), ref hold);
                return;
            }

            answer.Updates.Bits!.CopyTo(write.Updates.Bits!, 0);
            if (write.Forwarded is null)
            {
                var updates = write.Members is { } members ? UpdateReplies.Of(members) : UpdateReplies.Of(write.Update);
                updates!.Apply(write.Updates.Bits);
            }
        }

        if (write.Forwarded is { } forwarded)
        {
            forwarded.ReleaseInput();
            forwarded.Replies.Replay(forwarded.CorrelationId, answer.Result, answer.Updates);
        }

        DecideSuccess(write, answer.Result, ref hold);
    }
}
