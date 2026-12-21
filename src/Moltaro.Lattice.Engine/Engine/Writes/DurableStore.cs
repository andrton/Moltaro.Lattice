using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// The provider session of a Durable master, used in one turn at a time (_turn), and the admission state
// its last commit installed (docs/design/operation-retry-protocol.md#one-durable-transition). A failed
// transaction ends as docs/design/milestone-1-engine-contract.md, "How a failure of the store ends", says,
// within one deadline for every attempt of the call (StoreRecovery). EngineDatabase releases the session
// after the close barrier and the child senders.
internal sealed class DurableStore(ILatticePersistenceSession session, DatabaseParts parts,
    TimeProvider time, TimeSpan timeout, TimeSpan recoveryWait, TimeSpan interval, TimeProvider leadershipTime,
    CancellationToken closing, long lastRootId, UnsavedChanges unsaved, Action? waitingForTurn)
{
    // Two clocks, one outside tests: time bounds each call to the session and a write's wait for the turn, and
    // paces the rotation and the retirement of the generations; leadershipTime times the recovery wait, its
    // pauses, the interval of the check of the leadership and its wait for the turn. So a test that moves time to
    // expire operations does not run the check, and a test of a recovery steps through it without expiring
    // operations.
    //
    // A turn covers a provider transaction and its local decision, so that a receipt cannot be read between
    // a commit and its publication. No caller waits for a turn under the write lock.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile AdmissionState _state = null!;
    private volatile bool _ended;

    // What the session calls whenever the store has taken more of a commit or of a save of the base. The deadline of
    // an attempt does not use it yet: an attempt has one deadline, whatever it carries.
    public static readonly Action Progressed = static () => { };

    // Under the turn: the last generation whose receipts are known removed. Kept apart from the journal and the
    // admission state, and 0 at open, so that a retirement after an open removes what a crash left behind.
    private long _removedThrough;

    // Set once the leadership could not be confirmed within the recovery wait, the close began during a
    // recovery, or another master has taken the store: the master faults, and nothing is sent to the store
    // any more.
    public bool Ended => _ended;

    // Ends with the close of the master.
    public CancellationToken Closing => closing;

    // Under the coordinator's write lock. No retained receipt lives here.
    public DurableAdmissions Admissions { get; } = new(parts.Arena.Budget, time);

    public Arena Arena => parts.Arena;
    public RootTable Roots => parts.Roots;
    public int SchemaVersion => parts.Schema.Version;
    public long LastRootId { get; set; } = lastRootId;

    // Under the coordinator's write lock: what the saved base is missing.
    public UnsavedChanges Unsaved => unsaved;
    public long Generation => _state.Generation;
    public long Now => Math.Max(_state.Floor, time.GetUtcNow().UtcTicks);
    public bool RotationDue => _state.Due(Now);

    public async Task InitializeAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        var head = session.HeadAtOpen;
        var initial = AdmissionState.Open(head, time.GetUtcNow().UtcTicks, retention.Ticks);
        try
        {
            await session.CommitAsync(head.Sequence, head.LastRootId, initial.Encode(),
                ReadOnlyMemory<LatticePersistenceDecision>.Empty, Progressed, cancellationToken).ConfigureAwait(false);
        }
        catch (LatticeException error) when (error.Error == LatticeErrorEnum.LeadershipLost)
        {
            // The open fails as a refused open does; the application never receives this code.
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The master lost its store while it opened.", error);
        }

        _state = initial;
    }

    public Task EnterAsync(CancellationToken cancellationToken)
    {
        waitingForTurn?.Invoke();
        return _turn.WaitAsync(cancellationToken);
    }

    public void Leave() => _turn.Release();

    // After a fault: once the turn in progress has ended, ends the store, so that no turn sends anything to the
    // session any more.
    public async Task EndAsync()
    {
        await _turn.WaitAsync().ConfigureAwait(false);
        _ended = true;
        _turn.Release();
    }
    public CancellationTokenSource Deadline() => new(timeout, time);
    public bool TimedOut(long start) => time.GetElapsedTime(start) >= timeout;

    // How long a turn can be held: an attempt, the recovery wait after its failure, and a last attempt
    // started just before that wait ends.
    public CancellationTokenSource TurnDeadline() => new(TurnBound, time);

    private TimeSpan TurnBound => recoveryWait + timeout + timeout;

    // The confirmed state decides what may be reported as expired. A candidate
    // that refuses more must be committed first.
    public bool Accepts(long generation) => _state.Accepts(generation);
    public AdmissionState Candidate() => _state.Advance(Now, _state.Retention);

    // Before reporting an expiry, persist the evidence for that decision.
    // A restart after a UTC correction must not make the ID usable again.
    public async ValueTask AdvanceAsync(long floor, CancellationToken cancellationToken)
    {
        if (floor <= _state.Floor)
        {
            return;
        }

        var candidate = _state.Advance(floor, _state.Retention);
        await CommitAsync(candidate, LastRootId, ReadOnlyMemory<LatticePersistenceDecision>.Empty,
            cancellationToken).ConfigureAwait(false);
    }

    // Under the turn: marks retired, by a commit of its own, the generations the candidate state has let go, before
    // any of their receipts is removed (RemoveRetiredAsync).
    public async ValueTask MarkRetiredAsync(CancellationToken cancellationToken)
    {
        var candidate = Candidate();
        if (candidate.Retirable > _state.Retired)
        {
            await CommitAsync(candidate.Retire(candidate.Retirable), LastRootId, ReadOnlyMemory<LatticePersistenceDecision>.Empty,
                cancellationToken).ConfigureAwait(false);
        }
    }

    // Under the turn: removes at most limit receipts of the retired generations, and returns how many; 0 once every
    // one is removed. A removal that lost the store recovers and removes again, which removes the same rows or none.
    public async ValueTask<int> RemoveRetiredAsync(int limit, CancellationToken cancellationToken)
    {
        var retired = _state.Retired;
        if (_removedThrough == retired)
        {
            return 0;
        }

        using var recovery = new StoreRecovery(recoveryWait, leadershipTime);
        while (true)
        {
            ThrowIfEnded();
            try
            {
                var removed = await AttemptAsync(token => session.RemoveReceiptsAsync(retired, limit, token), recovery.Deadline,
                    cancellationToken).ConfigureAwait(false);
                if (removed < limit)
                {
                    _removedThrough = retired;
                }

                return removed;
            }
            catch (Exception error) when (!Definite(error))
            {
                // The connection that held the leadership has ended, or the removal may have committed.
            }

            await RecoverAsync(recovery, uncertain: false, cancellationToken).ConfigureAwait(false);
        }
    }

    // Under the turn: commits the transaction, through a recovery when it fails (see the class). The token
    // ends the whole call. A definite failure is thrown as the session gave it. Once the store has ended,
    // IndeterminateOutcome when the transaction may have committed, otherwise Unavailable.
    public async ValueTask<ulong> CommitAsync(AdmissionState state, long lastRoot,
        ReadOnlyMemory<LatticePersistenceDecision> decisions, CancellationToken cancellationToken)
    {
        ThrowIfEnded();
        var expected = parts.Clock.Sequence;
        var encoded = state.Encode();
        using var recovery = new StoreRecovery(recoveryWait, leadershipTime);
        var step = StoreStepEnum.Send;

        // True while the transaction may have committed.
        var uncertain = false;
        while (true)
        {
            switch (step)
            {
                case StoreStepEnum.Send:
                    try
                    {
                        var committed = await AttemptAsync(
                            token => session.CommitAsync(expected, lastRoot, encoded, decisions, Progressed, token),
                            recovery.Deadline, cancellationToken).ConfigureAwait(false);
                        _state = state;
                        return committed;
                    }
                    catch (Exception error) when (!Definite(error))
                    {
                        // A lost leadership sent nothing; any other failure may have committed.
                        uncertain = error is not LatticeException { Error: LatticeErrorEnum.LeadershipLost };
                        step = StoreStepEnum.Recover;
                    }

                    break;

                case StoreStepEnum.Settle:
                    try
                    {
                        var first = decisions.Span[0].Admission.OperationId;
                        var receipt = await AttemptAsync(token => session.FindReceiptAsync(first, token),
                            recovery.Deadline, cancellationToken).ConfigureAwait(false);
                        if (receipt is not null)
                        {
                            _state = state;
                            return expected + Successes(decisions.Span);
                        }

                        // Absent once the leadership is confirmed: the transaction can no longer commit.
                        step = StoreStepEnum.Send;
                    }
                    catch (Exception)
                    {
                        step = StoreStepEnum.Recover;
                    }

                    break;

                default:
                    await RecoverAsync(recovery, uncertain, cancellationToken).ConfigureAwait(false);

                    // An empty transaction only replaces the admission state: sending it again is the same.
                    step = uncertain && !decisions.IsEmpty ? StoreStepEnum.Settle : StoreStepEnum.Send;
                    break;
            }
        }
    }

    // Under the turn, for the check of the leadership: returns while this session leads, also after taking
    // the leadership back; throws when it did not within the recovery wait or the turn was not had in time.
    public async ValueTask CheckLeadershipAsync()
    {
        using (var deadline = new CancellationTokenSource(TurnBound, leadershipTime))
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, closing))
        {
            await EnterAsync(waiting.Token).ConfigureAwait(false);
        }

        try
        {
            if (_ended)
            {
                return;
            }

            using var recovery = new StoreRecovery(recoveryWait, leadershipTime);
            await RecoverAsync(recovery, uncertain: false, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Leave();
        }
    }

    // For the check of the leadership: waits for the next one; false once the close has begun.
    public ValueTask<bool> WaitForCheckAsync() => WaitAsync(interval, leadershipTime);

    // For the rotation of the master's own work: waits until the current generation is due by the UTC clock, or a
    // generation duration when it is due already or not within one; false once the close has begun. The clock, not
    // Now, which stands still while the clock is behind the confirmed floor; the bound measures again a clock that is
    // far behind or is corrected.
    public ValueTask<bool> WaitForRotationAsync()
    {
        var left = _state.UntilDue(time.GetUtcNow().UtcTicks);
        var period = WriteCoordinator.GenerationDuration;
        return WaitAsync(left > 0 && left < period.Ticks ? TimeSpan.FromTicks(left) : period, time);
    }

    // For the retirement of the master's own work: waits a generation duration; false once the close has begun.
    public ValueTask<bool> WaitForRetirementAsync() => WaitAsync(WriteCoordinator.GenerationDuration, time);

    private async ValueTask<bool> WaitAsync(TimeSpan delay, TimeProvider clock)
    {
        try
        {
            // Task.Delay with a TimeProvider truncates to whole milliseconds: a rest below one would end at once, and
            // a rotation due in less than a millisecond would loop without a timer until that time.
            await Task.Delay(PositionClock.TimerDelay(delay), clock, closing).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Under the turn: confirms the leadership until it holds, pausing between two attempts. Throws, and the
    // store has ended, when another master has taken the store, the recovery wait has passed or the close has
    // begun; throws OperationCanceledException when only the caller's token ended the wait.
    private async ValueTask RecoverAsync(StoreRecovery recovery, bool uncertain, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(recovery.Begin(), closing, cancellationToken);
        try
        {
            while (true)
            {
                var pause = recovery.NextPause();
                if (pause > TimeSpan.Zero)
                {
                    await Task.Delay(pause, leadershipTime, waiting.Token).ConfigureAwait(false);
                }

                bool leads;
                try
                {
                    leads = await AttemptAsync(session.ConfirmLeadershipAsync, waiting.Token).ConfigureAwait(false);
                }
                catch (Exception) when (!waiting.IsCancellationRequested)
                {
                    // The store cannot be reached, or an earlier connection still holds the leadership.
                    continue;
                }

                if (leads)
                {
                    return;
                }

                throw End(uncertain, "Another master has taken the store.");
            }
        }
        catch (Exception) when (!_ended && waiting.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw End(uncertain, "The store could not be reached within the storage recovery wait.");
        }
    }

    // One call to the session, with a deadline of its own, PersistenceAttemptTimeout, inside the bounds given.
    private async ValueTask<T> AttemptAsync<T>(Func<CancellationToken, ValueTask<T>> call, CancellationToken bound,
        CancellationToken cancellationToken = default)
    {
        using var attempt = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token, bound, cancellationToken);
        return await call(linked.Token).ConfigureAwait(false);
    }

    private void ThrowIfEnded()
    {
        if (_ended)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "This master no longer leads its store.");
        }
    }

    private LatticeException End(bool uncertain, string reason)
    {
        _ended = true;
        return uncertain
            ? new LatticeException(LatticeErrorEnum.IndeterminateOutcome, $"{reason} The write may have committed.")
            : new LatticeException(LatticeErrorEnum.Unavailable, reason);
    }

    // Nothing of the call took effect, and the session still leads.
    internal static bool Definite(Exception error) =>
        error is OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable };

    private static ulong Successes(ReadOnlySpan<LatticePersistenceDecision> decisions)
    {
        var successes = 0UL;
        foreach (var decision in decisions)
        {
            if (decision.Effects.HasValue)
            {
                successes++;
            }
        }

        return successes;
    }

    // A status request: one attempt, bounded by the caller.
    public async ValueTask<LatticePersistenceReceipt?> FindAsync(LatticeOperationId id, CancellationToken cancellationToken)
    {
        var receipt = await session.FindReceiptAsync(id, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Valid(id, receipt);
    }

    // Under the turn, for a retry or a forwarded write: reads its receipt. A read that lost the store recovers
    // and reads again, within the recovery the writes of one turn share; a read the store refused is reported
    // as it is, and the master goes on.
    private async ValueTask<LatticePersistenceReceipt?> FindRecoveringAsync(LatticeOperationId id, StoreRecovery recovery,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            ThrowIfEnded();
            try
            {
                var receipt = await AttemptAsync(token => session.FindReceiptAsync(id, token), recovery.Deadline,
                    cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return Valid(id, receipt);
            }
            catch (Exception error) when (!Definite(error))
            {
                // The connection that held the leadership has ended: take it back, then read again.
            }

            await RecoverAsync(recovery, uncertain: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private LatticePersistenceReceipt? Valid(LatticeOperationId id, LatticePersistenceReceipt? value)
    {
        if (value is not { } receipt)
        {
            return null;
        }

        var admission = receipt.Admission;
        if (admission.OperationId != id || admission.Fingerprint.Length != 32 ||
            admission.AdmittedAt >= admission.ExpiresAt ||
            receipt.State is not (LatticeOperationStateEnum.Committed or LatticeOperationStateEnum.Rejected) ||
            receipt.Sequence > parts.Clock.Sequence)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The provider returned an invalid operation receipt.");
        }

        return receipt;
    }

    // A retry or a forwarded request reads its receipt before preparation. Without
    // one, the ID must still be admissible at the time this turn observed.
    public async ValueTask ResolveAsync(List<DurableAttempt> attempts)
    {
        using (var recovery = new StoreRecovery(recoveryWait, leadershipTime))
        {
            foreach (var attempt in attempts)
            {
                var token = attempt.Write.Token;
                try
                {
                    attempt.Receipt = await FindRecoveringAsync(attempt.Identity.Id, recovery, token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    attempt.Failure = token.IsCancellationRequested
                        ? new OperationCanceledException(token)
                        : StorageFailure(error, dispatched: false);
                }
            }
        }

        var candidate = Candidate();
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

        if (expired)
        {
            await AdvanceAsync(candidate.Floor, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // Before storage dispatch a failure has no effect. Once a mutation was
    // handed over, only the provider can certify a rollback.
    internal static LatticeException StorageFailure(Exception error, bool dispatched)
    {
        var uncertain = dispatched && error is not OperationCanceledException
            and not LatticeException { Error: LatticeErrorEnum.Unavailable };
        return uncertain
            ? new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The provider could not confirm the write.", error)
            : new LatticeException(LatticeErrorEnum.Unavailable, "The provider could not complete the write.", error);
    }
}
