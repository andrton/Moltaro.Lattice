using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // One session turn. ID ownership starts before the lookup and lasts until
    // publication or a definite refusal. Review every absence again after a
    // duplicate rolls back the entire candidate (operation-retry-protocol.md).
    private async ValueTask<Hold> AdmitGroupAsync(DurableStore store)
    {
        var hold = default(Hold);
        var attempts = new List<DurableAttempt>(CommitGroup.MaxOperations);
        lock (_writes)
        {
            while (attempts.Count < CommitGroup.MaxOperations && _admissions.TakeFirst() is { } write)
            {
                write.State = PendingWriteStateEnum.Admitting;
                attempts.Add(store.Admissions.Find(write.OperationId)!);
            }
        }

        try
        {
            await store.AdmitGroupAsync(attempts).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (_writes)
            {
                foreach (var attempt in attempts)
                {
                    DecideFailure(attempt.Write, DurableStore.StorageFailure(error, dispatched: true), ref hold);
                }

                FaultStore(ref hold);
            }

            return hold;
        }

        lock (_writes)
        {
            foreach (var attempt in attempts)
            {
                FinishAdmission(attempt, ref hold);
            }

            StartReadyAndCommit(ref hold);
        }

        return hold;
    }

    // Under Writes. Prepare every fresh or resumed write in admission order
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
                if (receipt.State != LatticeOperationStateEnum.Pending)
                {
                    Replay(write, DurableOutcome.Decode(receipt), ref hold);
                    return;
                }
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
