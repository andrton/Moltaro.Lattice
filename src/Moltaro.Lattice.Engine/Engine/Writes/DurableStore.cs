using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// One provider session has one user at a time. A turn covers a provider
// transition and its local decision. In particular a receipt cannot be read
// after a commit but before the matching publication. No caller waits for a
// turn while holding the write lock. The session is released by EngineDatabase
// only after the close barrier has drained and the child senders have stopped.
internal sealed class DurableStore(ILatticePersistenceSession session, DatabaseParts parts,
    TimeProvider time, TimeSpan timeout, long lastRootId)
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile AdmissionState _state = null!;

    // Under the coordinator's write lock. No retained receipt lives here.
    public DurableAdmissions Admissions { get; } = new(parts.Arena.Budget, time);

    public Arena Arena => parts.Arena;
    public RootTable Roots => parts.Roots;
    public int SchemaVersion => parts.Schema.Version;
    public long LastRootId { get; set; } = lastRootId;
    public long Generation => _state.Generation;
    public long Floor => _state.Floor;
    public long Now => Math.Max(_state.Floor, time.GetUtcNow().UtcTicks);
    public bool RotationDue => _state.Due(Now);

    public async Task InitializeAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        var initial = AdmissionState.Open(session.HeadAtOpen, time.GetUtcNow().UtcTicks, retention.Ticks);
        if (!await session.AdmitAsync(initial.Encode(), ReadOnlyMemory<LatticePersistenceAdmission>.Empty,
            cancellationToken).ConfigureAwait(false))
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The provider refused the initial admission state.");
        }

        _state = initial;
    }

    public Task EnterAsync(CancellationToken cancellationToken) => _turn.WaitAsync(cancellationToken);
    public void Leave() => _turn.Release();
    public CancellationTokenSource Deadline() => new(timeout, time);
    public bool TimedOut(long start) => time.GetElapsedTime(start) >= timeout;

    public AdmissionState Candidate() => _state.Advance(Now, _state.Retention);

    private async ValueTask<bool> AdmitAsync(AdmissionState candidate, ReadOnlyMemory<LatticePersistenceAdmission> group,
        CancellationToken cancellationToken)
    {
        if (!await session.AdmitAsync(candidate.Encode(), group, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        _state = candidate;
        return true;
    }

    // Before reporting an expiry, persist the evidence for that decision.
    // A restart after a UTC correction must not make the ID usable again.
    public async ValueTask AdvanceAsync(long floor, CancellationToken cancellationToken)
    {
        if (floor <= _state.Floor)
        {
            return;
        }

        var candidate = _state.Advance(floor, _state.Retention);
        if (!await AdmitAsync(candidate, ReadOnlyMemory<LatticePersistenceAdmission>.Empty,
            cancellationToken).ConfigureAwait(false))
        {
            throw new LatticeException(LatticeErrorEnum.Unavailable, "The provider refused the updated admission state.");
        }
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
            receipt.State == LatticeOperationStateEnum.Pending && (receipt.Sequence.HasValue || !receipt.Outcome.IsEmpty) ||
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
            var id = attempt.Identity.Id;
            var receipt = await FindAsync(id, linked.Token).ConfigureAwait(false);
            lock (parts.Writes)
            {
                attempt.Receipt = receipt;
                if (receipt is { State: LatticeOperationStateEnum.Pending } pending)
                {
                    // This admission is already durable. Its status cannot
                    // depend on the other lookups or admissions in the group.
                    attempt.Expires = pending.Admission.ExpiresAt.UtcTicks;
                }
            }
        }
        catch (Exception error)
        {
            attempt.Failure = token.IsCancellationRequested
                ? new OperationCanceledException(token)
                : StorageFailure(error, dispatched: false);
        }
    }

    public async ValueTask AdmitGroupAsync(List<DurableAttempt> attempts)
    {
        foreach (var attempt in attempts)
        {
            if (attempt.Lookup)
            {
                await ResolveAsync(attempt).ConfigureAwait(false);
            }
        }

        var fresh = new LatticePersistenceAdmission[attempts.Count];
        var expired = false;
        var observed = Floor;
        while (true)
        {
            // A duplicate rolls back the promises, but time already observed
            // when checking the other requests must not move backwards.
            observed = Math.Max(observed, Now);
            var candidate = _state.Advance(observed, _state.Retention);
            var count = 0;
            foreach (var attempt in attempts)
            {
                if (attempt.Failure is not null || attempt.Write.Token.IsCancellationRequested)
                {
                    continue;
                }

                var id = attempt.Identity.Id;
                if (attempt.Receipt is { } receipt)
                {
                    if (candidate.Floor < receipt.Admission.ExpiresAt.UtcTicks)
                    {
                        continue;
                    }
                }
                else if (candidate.Accepts(id.Generation))
                {
                    fresh[count++] = candidate.Admit(attempt.Identity);
                    continue;
                }

                expired = true;
                attempt.Failure = OperationReceipts.Expired(id);
            }

            if (count == 0)
            {
                if (expired)
                {
                    using var deadline = Deadline();
                    await AdvanceAsync(candidate.Floor, deadline.Token).ConfigureAwait(false);
                }

                return;
            }

            bool admittedGroup;
            using (var deadline = Deadline())
            {
                admittedGroup = await AdmitAsync(candidate, fresh.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
            }

            if (admittedGroup)
            {
                lock (parts.Writes)
                {
                    for (var index = 0; index < count; index++)
                    {
                        var admitted = fresh[index];
                        Admissions.Find(admitted.OperationId)!.Expires = admitted.ExpiresAt.UtcTicks;
                    }
                }

                return;
            }

            // This session is exclusive. A duplicate must reveal at least one
            // pre-existing ID. Never spin on an unexplained rollback.
            var resolved = false;
            foreach (var attempt in attempts)
            {
                if (attempt.Failure is null && attempt.Receipt is null)
                {
                    await ResolveAsync(attempt).ConfigureAwait(false);
                    resolved |= attempt.Receipt.HasValue || attempt.Failure is not null;
                }
            }

            if (!resolved)
            {
                throw new LatticeException(LatticeErrorEnum.Unavailable, "The duplicate receipt could not be resolved.");
            }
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

    public ValueTask<ulong> CommitAsync(long lastRoot, ReadOnlyMemory<LatticePersistenceDecision> decisions,
        CancellationToken cancellationToken) =>
        session.CommitAsync(parts.Clock.Sequence, lastRoot, decisions, cancellationToken);
}
