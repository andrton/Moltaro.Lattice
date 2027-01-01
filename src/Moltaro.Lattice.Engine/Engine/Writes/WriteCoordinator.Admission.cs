using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes;

internal sealed partial class WriteCoordinator
{
    // Enters the barrier of the close, with the scope the write leaves it by; inside it the write is decided
    // at its admission (Start). False, with the refusal and outside the barrier, by the precedence of
    // docs/design/milestone-1-engine-contract.md, "The lifecycle of an instance": the barrier refuses only
    // after Closed, and at the call the token (OperationCanceledException) ranks before Closed
    // (ObjectDisposedException).
    private bool TryEnter(CancellationToken cancellationToken, out CloseBarrier.Scope scope,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out Exception? refusal)
    {
        refusal = null;

        if (_barrier.TryEnter(out scope))
        {
            return true;
        }

        var closed = _lifecycle.Read();

        refusal = cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken) : closed.ReadRefusal();

        return false;
    }

    // A forwarded request already carries the identity captured on its originating node; a write made here
    // has the ID it repeats, or none yet.
    private ValueTask<LatticeWriteResult> Admit(in WriteSubmission submission, LatticeOperationId repeatOf,
        CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        var id = submission.Forwarded?.Operation.Id ?? repeatOf;
        var started = _operationTime.GetTimestamp();
        var reserved = false;
        try
        {
            if (_store is null && submission.IsDelete)
            {
                var room = _receipts!.ReserveDeleteAsync(id, started, submission.Forwarded?.Deadline, cancellationToken);
                if (!room.IsCompletedSuccessfully)
                {
                    return AdmitAfterRoomAsync(room, submission, id, started, repeatOf, scope, cancellationToken);
                }

                reserved = room.Result;
            }
        }
        catch (Exception failure)
        {
            return RefuseBeforeAdmission(submission.Forwarded, scope, id, failure);
        }

        return Identify(submission, id, started, reserved, repeatOf, scope, cancellationToken);
    }

    private async ValueTask<LatticeWriteResult> AdmitAfterRoomAsync(ValueTask<bool> room, WriteSubmission submission,
        LatticeOperationId id, long started, LatticeOperationId repeatOf, CloseBarrier.Scope scope, CancellationToken cancellationToken)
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

        var result = Identify(submission, id, started, reserved, repeatOf, scope, cancellationToken);
        submission = default;
        return await result.ConfigureAwait(false);
    }

    // The write takes a new ID when it has none, on a Durable master once it has its slot (AdmitDurableAsync); whether it
    // repeats one decides on a Durable master whether its admission looks for a receipt (StartAdmission).
    private ValueTask<LatticeWriteResult> Identify(in WriteSubmission submission, LatticeOperationId id,
        long started, bool reserved, LatticeOperationId repeatOf, CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        try
        {
            if (_store is { } store)
            {
                if (id.IsValid && id.History != _clock.History)
                {
                    throw PositionClock.OtherHistory();
                }

                return AdmitDurableAsync(store, submission, id, started, repeatOf, scope, false, false, cancellationToken);
            }

            if (!id.IsValid)
            {
                var fresh = new LatticeOperationId(_clock.History, Generation, Guid.NewGuid());
                if (_capture is not null)
                {
                    Capture(fresh, ref scope);
                }

                id = fresh;
            }

            var operation = Identity(submission, id);
            var outcome = Execute(submission, scope, operation, ref reserved, out var duplicate, cancellationToken);
            return duplicate is { } replay
                ? ReplayAsync(replay, submission, id, started, scope, cancellationToken)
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

    // Runs OperationSubmitting with a new ID before its write can execute, outside the lock and the barrier of the close:
    // the observer can veto the call or even close the database itself. A veto may throw an exception of an earlier
    // operation, so a failure here does not carry the new ID.
    private void Capture(LatticeOperationId fresh, ref CloseBarrier.Scope scope)
    {
        scope.Dispose();
        scope = default;
        _capture!(fresh);
        scope = _barrier.Enter();
    }

    private OperationIdentity Identity(in WriteSubmission submission, LatticeOperationId id) =>
        submission.Forwarded?.Operation ?? new OperationIdentity(id,
            submission.Members is { } members
                ? RequestEncoding.Fingerprint(SchemaFingerprint, members)
                : RequestEncoding.Fingerprint(SchemaFingerprint, submission.Table!, submission.Kind, submission.Key,
                    submission.Values, submission.Update, submission.Expected, submission.KeyWidths));

    private ValueTask<LatticeWriteResult> RefuseBeforeAdmission(ForwardedOrigin? forwarded, CloseBarrier.Scope scope,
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

        var outcome = ReturnOwnOutcome(forwarded, default, failure);
        scope.Dispose();
        return outcome;
    }

    private Action<Task>? JoinObserver(ForwardedOrigin? forwarded)
    {
        if (forwarded is null)
        {
            return _uncertainJoin;
        }

        return forwarded.Attempt is not null ? forwarded.Observe : null;
    }

    private async ValueTask<LatticeWriteResult> ReplayAsync(ValueTask<OperationAnswer> duplicate, WriteSubmission submission,
        LatticeOperationId id, long started, CloseBarrier.Scope scope, CancellationToken cancellationToken)
    {
        var forwarded = submission.Forwarded;
        var answer = default(OperationAnswer);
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

            answer = await OperationReceipts.JoinAsync(duplicate, id, started, _operationTime, _admissionTimeout,
                cancellationToken, JoinObserver(forwarded)).ConfigureAwait(false);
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
            // The failure the joined attempt ended with is its caller's too, and is given as it is: the attempt put its ID on
            // it, unless it is the application's own exception from OperationSubmitting, left as it is (DurableAttempt.Complete).
            var stamp = ReferenceEquals(failure, answer.Transient) ? default : id;
            return await RefuseBeforeAdmission(forwarded, scope, stamp, failure).ConfigureAwait(false);
        }

        if (forwarded is not null)
        {
            _beforeForwardedReply?.Invoke();

            // Recorded first: once the request lets go, its connection may tell the child that what has no reply did not run.
            forwarded.Replies.Replay(forwarded.CorrelationId, forwarded.ReplyCharge, answer.Result, answer.Updates);
            forwarded.ReleaseInput();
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
            duplicate = _receipts!.Admit(operation, submission, out var updates);
            if (duplicate.HasValue)
            {
                return default;
            }

            write = _spare ?? new PendingWrite(this);
            _spare = null;
            write.Begin(submission, operation.Id, updates, cancellationToken, ++_admitted);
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

                // No task or registration escaped, so the next caller can reuse this record as soon as the lock is
                // free; the call still owns the barrier scope. A forwarded write whose deadline was armed is let go
                // instead: its withdrawal may already be queued.
                if (forwarded is { DeadlineArmed: true })
                {
                    write.Registration.Unregister();
                }
                else
                {
                    write.ResetAfterItsCall();
                    _spare = write;
                }
            }
        }

        CarryOutDecisions(ref hold);

        if (!hold.OwnEnded)
        {
            return WaitForOutcome(write, hold.ResolveHere);
        }

        // Give a caller woken by this release a chance before a large writer takes the lock again.
        if (large)
        {
            Thread.Yield();
        }

        var own = ReturnOwnOutcome(forwarded, result, failure);
        scope.Dispose();
        return own;
    }

    // After the lock: the pending record owns the barrier. A last try on this thread
    // can still complete the write here, before any task or registration escapes.
    private ValueTask<LatticeWriteResult> WaitForOutcome(PendingWrite write, bool resolveHere)
    {
        if (resolveHere && _memory.Resolve(own: true))
        {
            var own = ReturnOwnOutcome(write.Forwarded, write.Outcome, write.Failure);
            write.LeaveBarrier();
            return own;
        }

        // A forwarded write registered its deadline when it began to wait (PendingWrite.ArmDeadline).
        if (write.Forwarded is null && write.Token.CanBeCanceled)
        {
            Register(write);
        }

        return write.Task;
    }

    // The outcome of a write its call gives itself, before the caller leaves the barrier of the close
    // (Admit). A forwarded write has its refusal recorded as its reply before it leaves, and its success
    // was recorded by the hold that published it; its task carries nothing, since no one looks at it
    // (Forward).
    private ValueTask<LatticeWriteResult> ReturnOwnOutcome(ForwardedOrigin? forwarded, LatticeWriteResult result, Exception? failure)
    {
        if (forwarded is not null)
        {
            if (failure is not null)
            {
                _beforeForwardedReply?.Invoke();
                forwarded.Refuse(failure);
            }

            return default;
        }

        return failure is null ? new ValueTask<LatticeWriteResult>(result) : ValueTask.FromException<LatticeWriteResult>(failure);
    }

    // Registers the cancellation of the token of a write that waits. A token already cancelled hands its
    // withdrawal to the pool at once. The registration is kept under the lock, so that the end of the
    // write, which unregisters it, finds it, or the write has ended before and it is unregistered here.
    private void Register(PendingWrite write)
    {
        var registration = write.RegisterWithdrawal();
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
}
