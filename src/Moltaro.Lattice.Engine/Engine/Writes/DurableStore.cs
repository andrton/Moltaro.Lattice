using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// The provider session of a Durable master, used in one turn at a time (_turn), and the admission state its last
// commit installed (docs/design/operation-retry-protocol.md#one-durable-transition). A failed transaction ends as
// docs/design/milestone-1-engine-contract.md, "How a failure of the store ends", says; no attempt of the call starts
// after its window (StoreRecovery). EngineDatabase releases the session after the close barrier and the child
// senders. Lock order: the turn first, then the write lock (parts.Writes), never the reverse.
internal sealed partial class DurableStore(ILatticePersistenceSession session, DatabaseParts parts,
    TimeProvider time, TimeSpan timeout, TimeSpan recoveryWait, TimeSpan interval, TimeProvider leadershipTime,
    CancellationToken closing, UnsavedChanges unsaved, Action? waitingForTurn, Action? beforeCall, Action? beforeEnd)
{
    // Two clocks, one outside tests: time also paces the rotation and the retirement of the generations,
    // leadershipTime the check of the leadership. What each bound counts on, and how they combine, is in the engine
    // contract, "How the bounds of one durable write combine".
    //
    // A turn covers a provider transaction and its local decision, so that a receipt cannot be read between
    // a commit and its publication. No caller waits for a turn under the write lock.
    private readonly StoreTurn _turn = new(time, recoveryWait + timeout + timeout, waitingForTurn);
    private volatile AdmissionState _state = null!;
    private volatile bool _ended;

    // Under the turn: the last generation whose receipts are known removed. Kept apart from the journal and the
    // admission state, and 0 at open, so that a retirement after an open removes what a crash left behind.
    private long _removedThrough;

    // The last answer of the store that it does not confirm, from the first such answer to the next confirmation. Set
    // under the turn.
    private volatile Exception? _unconfirmed;

    // Released under the turn when a store that did not confirm does so again and a rotation is due, which then does not wait
    // for its next time (WaitForRotationAsync). A rotation that the store refused for another reason waits for it.
    private readonly SemaphoreSlim _rotation = new(0, 1);

    // Set once a window ended without an answer of the store (StoreRecovery), the close began during a recovery or a call
    // that got no answer, or another master has taken the store: the master faults, and nothing is sent to the store any more.
    public bool Ended => _ended;

    // Whether the store answers and does not confirm what it is sent, for the status of the master.
    public bool IsNotConfirming => _unconfirmed is not null;

    // Ends with the close of the master.
    public CancellationToken Closing => closing;

    // Under the coordinator's write lock. No retained receipt lives here.
    public DurableAdmissions Admissions { get; } = new(parts.Arena.Budget, time);

    public Arena Arena => parts.Arena;
    public RootTable Roots => parts.Roots;
    public int SchemaVersion => parts.Schema.Version;

    // Set under the coordinator's write lock: the last stored root ID the journal gave, set before the roots it
    // numbered are published. The root table holds it as the mark a pass takes (RootTable.LastNumber).
    public long LastRootId
    {
        get => parts.Roots.LastNumber;
        set => parts.Roots.LastNumber = value;
    }

    // Under the coordinator's write lock: what the saved base is missing.
    public UnsavedChanges Unsaved => unsaved;
    public long Generation => _state.Generation;
    public long Now => Math.Max(_state.Floor, time.GetUtcNow().UtcTicks);
    public bool RotationDue => _state.Due(Now);

    public async Task InitializeAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        var head = session.HeadAtOpen;
        var initial = AdmissionState.Open(head, time.GetUtcNow().UtcTicks, retention.Ticks);

        // All that a call given up still holds.
        var store = session;
        var state = initial.Encode();
        try
        {
            // Bounded by the end of the open alone, whatever progress it makes, and given up there as every commit is: a
            // provider keeps it while the store may still take what it was lent. The state of a master that nobody has is harmless.
            await ProviderCall.MakeAsync(call => store.CommitAsync(head.Sequence, head.LastRootId, state,
                ReadOnlyMemory<LatticePersistenceDecision>.Empty, static () => { }, call.Token).AsTask(),
                cancellationToken, rest: TimeSpan.Zero, time).ConfigureAwait(false);
        }
        catch (LatticeException error) when (error.Error is LatticeErrorEnum.LeadershipLost or LatticeErrorEnum.IndeterminateOutcome)
        {
            // The open fails as a refused open does, or ends as cancelled; the application never receives these codes. No write
            // of its own is in question, and the open can be repeated.
            var reason = $"The master could not store its first state. {error.Message}";
            throw cancellationToken.IsCancellationRequested
                ? new OperationCanceledException(reason, error, cancellationToken)
                : new LatticeException(LatticeErrorEnum.Unavailable, reason, error);
        }

        _state = initial;
    }

    // Fails with Unavailable once the bound of the turn passes (StoreTurn), and with endsWithWindow also when a window ends
    // in which the store did not confirm (RecoverAsync); the token ends the wait.
    public Task EnterAsync(CancellationToken cancellationToken, bool endsWithWindow = false) =>
        _turn.EnterAsync(time, cancellationToken, endsWithWindow);

    // Under the turn: the run of the writes that holds it, on whose threads its calls start. Every other holder has none.
    public StoreRun? Run { get; set; }

    public void Leave()
    {
        Run = null;
        _turn.Leave();
    }

    // For the tests of the engine (EngineDatabase.UnderWay).
    public bool IsInUse => _turn.IsHeld;

    // After a fault or at the close: once the turn in progress has ended, ends the store, so that no turn sends anything
    // to the session any more. False when it had ended already.
    public async Task<bool> EndAsync()
    {
        beforeEnd?.Invoke();
        await _turn.EnterAsync(clock: null, CancellationToken.None).ConfigureAwait(false);
        var endsNow = !_ended;
        _ended = true;
        _turn.Leave();
        return endsNow;
    }

    public CancellationTokenSource Deadline() => new(timeout, time);
    public bool TimedOut(long start) => time.GetElapsedTime(start) >= timeout;

    // Under the write lock (parts.Writes): the state at the time now, which keeps the generation of every active attempt
    // (AdmissionState.Advance). A write made here takes its new ID and registers its attempt in one step under that lock
    // (WriteCoordinator.AdmitDurableAsync), so a candidate sees the attempt, or is taken before the ID is made. A
    // candidate that refuses more must be committed before an expiry is reported (AdvanceAsync).
    public AdmissionState Candidate() => Candidate(Now);

    private AdmissionState Candidate(long floor) => _state.Advance(floor, _state.Retention, Admissions.Pinned);

    // Under the turn. Before reporting an expiry, persist the evidence for that decision.
    // A restart after a UTC correction must not make the ID usable again.
    public async ValueTask AdvanceAsync(long floor)
    {
        if (floor <= _state.Floor)
        {
            return;
        }

        AdmissionState candidate;
        lock (parts.Writes)
        {
            candidate = Candidate(floor);
        }

        await CommitAsync(candidate, LastRootId, decisions: null).ConfigureAwait(false);
    }

    // Under the turn: marks retired, by a commit of its own, the generations the candidate state has let go, before
    // any of their receipts is removed (RemoveRetiredAsync).
    public async ValueTask MarkRetiredAsync()
    {
        AdmissionState candidate;
        lock (parts.Writes)
        {
            candidate = Candidate();
        }

        if (candidate.Retirable > _state.Retired)
        {
            await CommitAsync(candidate.Retire(candidate.Retirable), LastRootId, decisions: null).ConfigureAwait(false);
        }
    }

    // Under the turn: removes at most limit receipts of the retired generations, and returns how many; 0 once every
    // one is removed. A removal that lost the store recovers and removes again, which removes the same rows or none.
    public async ValueTask<int> RemoveRetiredAsync(int limit)
    {
        var retired = _state.Retired;
        if (_removedThrough == retired)
        {
            return 0;
        }

        using var recovery = new StoreRecovery(recoveryWait, leadershipTime, _turn.Progress);
        while (true)
        {
            ThrowIfEnded();
            try
            {
                var removed = await CallInWindowAsync(new RemovalCall(session, retired, limit), recovery).ConfigureAwait(false);
                if (removed < limit)
                {
                    _removedThrough = retired;
                }

                return removed;
            }
            catch (Exception error) when (!Definite(error))
            {
                // The connection that held the leadership has ended, or the removal may have committed.
                recovery.Fail(error);
            }

            if (!await RecoverAsync(recovery, uncertain: false).ConfigureAwait(false))
            {
                throw new NotConfirmedException(recovery.Reason);
            }
        }
    }

    // Under the turn: commits the transaction, through a recovery when it fails (see the class). Without decisions it only
    // replaces the admission state. A definite failure is thrown as the session gave it, also one of a send that was given up,
    // and NotConfirmedException when the window ended, the store does not confirm and nothing can be in it.
    // UnsettledGroupException for a group that can be in it. Once the store has ended, IndeterminateOutcome when the
    // transaction may have committed, otherwise Unavailable.
    public async ValueTask<ulong> CommitAsync(AdmissionState state, long lastRoot, LentDecisions? decisions)
    {
        ThrowIfEnded();
        var expected = parts.Clock.Sequence;
        var encoded = state.Encode();
        using var recovery = new StoreRecovery(recoveryWait, leadershipTime, _turn.Progress);
        var step = StoreStepEnum.Send;

        // True while the transaction may have committed, by its last send that was made.
        var uncertain = false;
        CommitCall? sent = null;
        while (true)
        {
            // The store leads again and has rolled the last send back meanwhile: the group is settled, and is not sent again.
            if (step != StoreStepEnum.Recover && sent?.Rejection is { } rejection)
            {
                throw rejection;
            }

            switch (step)
            {
                case StoreStepEnum.Send:
                    // The deadline of the recovery bounds the start of a send and not the send, which a large group
                    // may need longer for. No earlier send of the group can still take effect here (see Settle).
                    if (recovery.Deadline.IsCancellationRequested)
                    {
                        throw new LatticeException(LatticeErrorEnum.Unavailable,
                            "The storage recovery wait passed before the write could be sent again.");
                    }

                    var call = new CommitCall(session, expected, lastRoot, encoded, decisions);
                    try
                    {
                        var committed = await CallAsync(call, recovery, CancellationToken.None).ConfigureAwait(false);
                        _state = state;
                        return committed;
                    }
                    catch (Exception error) when (!Definite(error))
                    {
                        // A lost leadership sent nothing; any other failure may have committed.
                        uncertain = error is not LatticeException { Error: LatticeErrorEnum.LeadershipLost };
                        if (uncertain)
                        {
                            sent = call;
                        }

                        recovery.Fail(error);
                        step = StoreStepEnum.Recover;
                    }

                    break;

                case StoreStepEnum.Settle:
                    try
                    {
                        if (await HoldsAsync(decisions!.First, recovery).ConfigureAwait(false))
                        {
                            _state = state;
                            return expected + decisions.Successes;
                        }

                        step = StoreStepEnum.Send;
                    }
                    catch (Exception error)
                    {
                        recovery.Fail(error);
                        step = StoreStepEnum.Recover;
                    }

                    break;

                default:
                    // One without decisions is sent again: it comes to the same.
                    var settles = uncertain && decisions is not null;
                    if (!await RecoverAsync(recovery, uncertain, sent).ConfigureAwait(false))
                    {
                        throw settles && sent!.Rejection is null
                            ? new UnsettledGroupException(state, decisions!.First, recovery.Reason)
                            : new NotConfirmedException(recovery.Reason);
                    }

                    step = settles ? StoreStepEnum.Settle : StoreStepEnum.Send;
                    break;
            }
        }
    }

    // Under the turn, once the leadership is confirmed: whether the store holds the transaction of the operation. One that
    // is absent now can no longer commit. Only the presence of the receipt counts, however old the ID is.
    private async ValueTask<bool> HoldsAsync(LatticeOperationId first, StoreRecovery recovery)
    {
        var receipts = await LookUpAsync(new[] { first }, recovery).ConfigureAwait(false);
        return receipts[0] is not null;
    }

    // For the check of the leadership: waits for the next one; false once the close has begun.
    public ValueTask<bool> WaitForCheckAsync() => WaitAsync(interval, leadershipTime);

    // For the rotation of the master's own work: waits until the current generation is due by the UTC clock, or a
    // generation duration when it is due already or not within one, and no longer than until an absence of the store ends
    // with a rotation due (ConfirmAsync); false once the close has begun. The clock, not Now, which stands still while the
    // clock is behind the confirmed floor; the bound measures again a clock that is far behind or is corrected.
    public async ValueTask<bool> WaitForRotationAsync()
    {
        var left = _state.UntilDue(time.GetUtcNow().UtcTicks);
        var period = WriteCoordinator.GenerationDuration;
        var delay = left > 0 && left < period.Ticks ? TimeSpan.FromTicks(left) : period;
        using var timer = new CancellationTokenSource(PeerDeadline.TimerDelay(delay), time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(closing, timer.Token);
        await _rotation.WaitAsync(either.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return !closing.IsCancellationRequested;
    }

    // For the retirement of the master's own work: waits a generation duration; false once the close has begun.
    public ValueTask<bool> WaitForRetirementAsync() => WaitAsync(WriteCoordinator.GenerationDuration, time);

    private async ValueTask<bool> WaitAsync(TimeSpan delay, TimeProvider clock)
    {
        try
        {
            // Task.Delay with a TimeProvider truncates to whole milliseconds: a rest below one would end at once, and
            // a rotation due in less than a millisecond would loop without a timer until that time.
            await Task.Delay(PeerDeadline.TimerDelay(delay), clock, closing).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Every call of the turn to the session starts here, with an attempt of its own, PersistenceAttemptTimeout from its last
    // progress, inside the bound given. No caller's token reaches it: a token that fires during a call ends the connection
    // that holds the store.
    private Task<T> CallAsync<T>(SessionCall<T> call, StoreRecovery recovery, CancellationToken bound) =>
        call.StartAsync(timeout, _turn.Progress, recovery, bound, Run, beforeCall);

    // Under the turn, for a call that can end as cancelled, which is no failure to recover from. Once the close has begun, it
    // ends the store: the store left the call without an answer, and the close would wait as long for each further one.
    private async ValueTask<T> CallInWindowAsync<T>(SessionCall<T> call, StoreRecovery recovery)
    {
        try
        {
            return await CallAsync(call, recovery, recovery.Deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested)
        {
            _ended = true;
            throw;
        }
    }

    private void ThrowIfEnded()
    {
        if (_ended)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "This master no longer leads its store.");
        }
    }

    // Nothing of the call took effect. The session still leads, or its next call reports that it does not.
    internal static bool Definite(Exception error) =>
        error is OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable };

    // Under the turn: one attempt to read the receipts of the operations, inside the window.
    private async ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> LookUpAsync(ReadOnlyMemory<LatticeOperationId> ids, StoreRecovery recovery)
    {
        var receipts = await CallInWindowAsync(new LookupCall(session, ids), recovery).ConfigureAwait(false);
        return receipts.Count == ids.Length ? receipts : throw InvalidReceipt();
    }

    // Under the turn: the receipts of the operations, in one query. One that lost the store is made again after a recovery
    // when a write waits for it, and is the only attempt of a status request alone; one the store refused is reported as it
    // is, and the master goes on.
    private async ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindAsync(ReadOnlyMemory<LatticeOperationId> ids, bool recovers)
    {
        using var recovery = new StoreRecovery(recoveryWait, leadershipTime, _turn.Progress);
        while (true)
        {
            ThrowIfEnded();
            try
            {
                return await LookUpAsync(ids, recovery).ConfigureAwait(false);
            }
            catch (Exception error) when (recovers && !Definite(error))
            {
                // The connection that held the leadership has ended: take it back, then read again.
                recovery.Fail(error);
            }

            if (!await RecoverAsync(recovery, uncertain: false).ConfigureAwait(false))
            {
                throw new NotConfirmedException(recovery.Reason);
            }
        }
    }

    private bool IsValid(LatticeOperationId id, LatticePersistenceReceipt receipt)
    {
        var admission = receipt.Admission;
        return admission.OperationId == id && admission.Fingerprint.Length == 32 &&
            admission.AdmittedAt < admission.ExpiresAt &&
            receipt.State is LatticeOperationStateEnum.Committed or LatticeOperationStateEnum.Rejected &&
            !(receipt.Sequence > parts.Clock.Sequence);
    }

    private static LatticeException InvalidReceipt() =>
        new(LatticeErrorEnum.Unavailable, "The provider returned an invalid operation receipt.");

    // Under the turn: looks up in one query every operation that waits for it. A retry or a forwarded request reads its
    // receipt before preparation; without one, the ID must still be admissible at the time this turn observed. A query
    // that failed ends every write that waited for it, and nothing of them was executed. Throws when an expiry could not
    // be saved; the status requests are not answered then.
    public async ValueTask ResolveAsync(List<DurableAttempt> attempts, List<StatusLookup> statuses)
    {
        var ids = new LatticeOperationId[attempts.Count + statuses.Count];
        if (ids.Length == 0)
        {
            return;
        }

        for (var place = 0; place < ids.Length; place++)
        {
            ids[place] = place < attempts.Count ? attempts[place].Identity.Id : statuses[place - attempts.Count].Id;
        }

        IReadOnlyList<LatticePersistenceReceipt?> receipts;
        try
        {
            receipts = await FindAsync(ids, recovers: attempts.Count != 0).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            foreach (var attempt in attempts)
            {
                attempt.Failure = LookupFailure(attempt, error);
            }

            return;
        }

        for (var place = 0; place < attempts.Count; place++)
        {
            var attempt = attempts[place];
            if (receipts[place] is { } receipt && !IsValid(attempt.Identity.Id, receipt))
            {
                attempt.Failure = LookupFailure(attempt, InvalidReceipt());
            }
            else
            {
                attempt.Receipt = receipts[place];
            }
        }

        AdmissionState candidate;
        lock (parts.Writes)
        {
            candidate = Candidate();
        }

        var expired = false;
        foreach (var attempt in attempts)
        {
            if (attempt.Failure is not null || attempt.Write.Token.IsCancellationRequested)
            {
                continue;
            }

            var id = attempt.Identity.Id;
            if (candidate.Expired(id, attempt.Receipt))
            {
                expired = true;
                attempt.Failure = OperationReceipts.Expired(id);
            }
        }

        for (var place = attempts.Count; place < ids.Length; place++)
        {
            expired |= candidate.Expired(ids[place], receipts[place]);
        }

        if (expired)
        {
            await AdvanceAsync(candidate.Floor).ConfigureAwait(false);
        }

        for (var place = attempts.Count; place < ids.Length; place++)
        {
            var status = statuses[place - attempts.Count];
            if (receipts[place] is not { } receipt || IsValid(status.Id, receipt))
            {
                status.Expired = candidate.Expired(status.Id, receipts[place]);
                status.Receipt = receipts[place];
            }
        }
    }

    // The write's token ended no query in flight; it is looked at here and in WriteCoordinator.FinishAdmission.
    public Exception LookupFailure(DurableAttempt attempt, Exception error)
    {
        var token = attempt.Write.Token;
        if (token.IsCancellationRequested)
        {
            return new OperationCanceledException(token);
        }

        return error is NotConfirmedException
            ? NotConfirmingFailure.OfRepeat(error.InnerException)
            : NotExecutedFailure.Because("The provider could not complete the lookup of the ID.", error);
    }

    // Before storage dispatch a failure has no effect. Once a mutation was
    // handed over, only the provider can certify a rollback.
    public LatticeException StorageFailure(Exception error, bool dispatched)
    {
        if (error is NotConfirmedException)
        {
            return NotConfirmingFailure.OfNewCall(error.InnerException);
        }

        return dispatched && !Definite(error)
            ? new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The provider could not confirm the write.", error)
            : NotExecutedFailure.Because("The provider could not complete the write.", error);
    }
}
