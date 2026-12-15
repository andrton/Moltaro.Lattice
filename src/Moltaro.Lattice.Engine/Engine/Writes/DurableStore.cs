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
// has committed, one whose receipt is absent is sent again. One deadline covers every attempt of the
// call, the storage recovery wait from its first failure. When it passes, the close begins, or
// another master has taken the store, the store has ended (Ended) and the master faults. The check
// of the leadership runs under the turn as well (CheckLeadershipAsync). The clock of the leadership
// times the recovery, its pauses and the checks (docs/design/milestone-1-engine-contract.md, "One
// store has one master").
internal sealed class DurableStore(ILatticePersistenceSession session, DatabaseParts parts,
    TimeProvider time, TimeSpan timeout, TimeSpan recovery, TimeSpan interval, TimeProvider leadershipTime,
    CancellationToken closing, long lastRootId, UnsavedChanges unsaved)
{
    // The first pause between two confirmations of the leadership, doubled after each up to LastPause. The
    // last pause bounds how late a store that has come back is noticed; a shorter one only adds attempts.
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan LastPause = TimeSpan.FromSeconds(1);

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

    private TimeSpan TurnBound => recovery + timeout + timeout;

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
    // ends the whole call; each attempt also has its own deadline. A definite failure is thrown as the
    // session gave it. Once the store has ended, IndeterminateOutcome when the transaction may have
    // committed, otherwise Unavailable.
    public async ValueTask<ulong> CommitAsync(AdmissionState state, long lastRoot,
        ReadOnlyMemory<LatticePersistenceDecision> decisions, CancellationToken cancellationToken)
    {
        if (_ended)
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "This master no longer leads its store.");
        }

        var expected = parts.Clock.Sequence;
        var encoded = state.Encode();
        CancellationTokenSource? recovering = null;
        var pause = TimeSpan.Zero;
        var uncertain = false;
        try
        {
            while (true)
            {
                var bound = recovering?.Token ?? CancellationToken.None;
                try
                {
                    // An empty transaction only replaces the admission state: sending it again is the same.
                    if (uncertain && !decisions.IsEmpty)
                    {
                        using var lookup = new CancellationTokenSource(timeout, time);
                        using var lookupBound = CancellationTokenSource.CreateLinkedTokenSource(
                            lookup.Token, bound, cancellationToken);
                        var first = decisions.Span[0].Admission.OperationId;
                        if (await session.FindReceiptAsync(first, lookupBound.Token).ConfigureAwait(false) is not null)
                        {
                            _state = state;
                            return expected + Successes(decisions.Span);
                        }
                    }

                    uncertain = false;
                    using var attempt = new CancellationTokenSource(timeout, time);
                    using var attemptBound = CancellationTokenSource.CreateLinkedTokenSource(
                        attempt.Token, bound, cancellationToken);
                    var committed = await session.CommitAsync(expected, lastRoot, encoded, decisions, attemptBound.Token)
                        .ConfigureAwait(false);
                    _state = state;
                    return committed;
                }
                catch (Exception error) when (uncertain || !Definite(error))
                {
                    // A lookup that failed leaves the outcome unknown; a lost leadership sent nothing.
                    uncertain |= error is not LatticeException { Error: LatticeErrorEnum.LeadershipLost };
                }

                recovering ??= new CancellationTokenSource(recovery, leadershipTime);
                pause = await RecoverAsync(recovering, pause, uncertain, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            recovering?.Dispose();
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

            using var recovering = new CancellationTokenSource(recovery, leadershipTime);
            await RecoverAsync(recovering, TimeSpan.Zero, uncertain: false, CancellationToken.None).ConfigureAwait(false);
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

    // Under the turn: confirms the leadership until it holds, pausing between two attempts, and returns the
    // pause for a next recovery of the same call. Throws, and the store has ended, when another master has
    // taken the store, the recovery wait has passed or the close has begun; throws
    // OperationCanceledException when only the caller's token ended the wait.
    private async ValueTask<TimeSpan> RecoverAsync(CancellationTokenSource recovering, TimeSpan pause, bool uncertain,
        CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(recovering.Token, closing, cancellationToken);
        try
        {
            while (true)
            {
                if (pause > TimeSpan.Zero)
                {
                    await Task.Delay(pause, leadershipTime, waiting.Token).ConfigureAwait(false);
                }

                pause = pause == TimeSpan.Zero ? FirstPause : TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, LastPause.Ticks));
                bool leads;
                try
                {
                    using var attempt = new CancellationTokenSource(timeout, leadershipTime);
                    using var attemptBound = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token, waiting.Token);
                    leads = await session.ConfirmLeadershipAsync(attemptBound.Token).ConfigureAwait(false);
                }
                catch (Exception) when (!waiting.IsCancellationRequested)
                {
                    // The store cannot be reached, or an earlier connection still holds the leadership.
                    continue;
                }

                if (leads)
                {
                    return pause;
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

    public async ValueTask<LatticePersistenceReceipt?> FindAsync(LatticeOperationId id, CancellationToken cancellationToken)
    {
        var value = await session.FindReceiptAsync(id, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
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

    private async ValueTask ResolveAsync(DurableAttempt attempt)
    {
        var token = attempt.Write.Token;
        try
        {
            using var deadline = Deadline();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, token);
            attempt.Receipt = await FindAsync(attempt.Identity.Id, linked.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            attempt.Failure = token.IsCancellationRequested
                ? new OperationCanceledException(token)
                : StorageFailure(error, dispatched: false);
        }
    }

    // A retry or a forwarded request reads its receipt before preparation. Without
    // one, the ID must still be admissible at the time this turn observed.
    public async ValueTask ResolveAsync(List<DurableAttempt> attempts)
    {
        foreach (var attempt in attempts)
        {
            await ResolveAsync(attempt).ConfigureAwait(false);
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
