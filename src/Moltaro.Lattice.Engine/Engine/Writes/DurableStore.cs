using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// One provider session has one user at a time: a turn covers a provider transaction and its
// local decision, so a receipt cannot be read between a commit and its publication. No caller
// waits for a turn under the write lock. EngineDatabase releases the session after the close
// barrier and the child senders. Each transaction installs its admission state once it commits
// (docs/design/operation-retry-protocol.md#one-durable-transition).
//
// A failed transaction is one of the three kinds of ILatticePersistenceSession. A definite failure
// goes to the caller as it is: nothing changed, the session still leads, and the master goes on.
// After an unknown outcome or the loss of the leadership the call takes the leadership back
// (RecoverAsync) and settles the outcome by the store: a group whose first receipt the store holds
// has committed, one whose receipt is absent is sent again. The receipt lookup of a retry or a
// forwarded write that lost the store recovers the same way. One deadline covers every attempt of
// the call (StoreRecovery). When it passes, the close begins, or another master has taken the
// store, the store has ended (Ended) and the master faults. The check of the leadership runs under
// the turn as well (CheckLeadershipAsync) (docs/design/milestone-1-engine-contract.md, "One store
// has one master").
//
// Two clocks, one clock outside tests. The clock of admission (time) bounds each call to the
// session and a write's wait for the turn. The clock of the leadership times the recovery wait, its
// pauses, the interval of the check and the check's wait for the turn. The check runs in the
// background on every Durable master: on a clock of its own, a test that moves the clock of
// admission to expire operations does not run it, and a test of a recovery steps through it without
// expiring operations.
internal sealed class DurableStore(ILatticePersistenceSession session, DatabaseParts parts,
    TimeProvider time, TimeSpan timeout, TimeSpan recoveryWait, TimeSpan interval, TimeProvider leadershipTime,
    CancellationToken closing, long lastRootId, UnsavedChanges unsaved)
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile AdmissionState _state = null!;
    private volatile bool _ended;

    // Set once the leadership could not be confirmed within the recovery wait or another master has
    // taken the store: the master faults, and nothing is sent to the store any more.
    public bool Ended => _ended;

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
                ReadOnlyMemory<LatticePersistenceDecision>.Empty, cancellationToken).ConfigureAwait(false);
        }
        catch (LatticeException error) when (error.Error == LatticeErrorEnum.LeadershipLost)
        {
            // The open fails as a refused open does; the application never receives this code.
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The master lost its store while it opened.", error);
        }

        _state = initial;
    }

    public Task EnterAsync(CancellationToken cancellationToken) => _turn.WaitAsync(cancellationToken);
    public void Leave() => _turn.Release();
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
                            token => session.CommitAsync(expected, lastRoot, encoded, decisions, token),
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
    public async ValueTask<bool> WaitForCheckAsync()
    {
        try
        {
            await Task.Delay(interval, leadershipTime, closing).ConfigureAwait(false);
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
            var open = attempt.Receipt is { } receipt
                ? candidate.Floor < receipt.Admission.ExpiresAt.UtcTicks
                : candidate.Accepts(id.Generation);
            if (!open)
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
