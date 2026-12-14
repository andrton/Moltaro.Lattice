using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Writes;

// One provider session has one user at a time: a turn covers a provider transaction and its
// local decision, so a receipt cannot be read between a commit and its publication. No caller
// waits for a turn under the write lock. EngineDatabase releases the session after the close
// barrier and the child senders. Each transaction installs its admission state once it commits
// (docs/design/operation-retry-protocol.md#one-durable-transition).
internal sealed class DurableStore(ILatticePersistenceSession session, DatabaseParts parts,
    TimeProvider time, TimeSpan timeout, long lastRootId, UnsavedChanges unsaved)
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private volatile AdmissionState _state = null!;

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
        await session.CommitAsync(head.Sequence, head.LastRootId, initial.Encode(),
            ReadOnlyMemory<LatticePersistenceDecision>.Empty, cancellationToken).ConfigureAwait(false);
        _state = initial;
    }

    public Task EnterAsync(CancellationToken cancellationToken) => _turn.WaitAsync(cancellationToken);
    public void Leave() => _turn.Release();
    public CancellationTokenSource Deadline() => new(timeout, time);
    public bool TimedOut(long start) => time.GetElapsedTime(start) >= timeout;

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

    public async ValueTask<ulong> CommitAsync(AdmissionState state, long lastRoot,
        ReadOnlyMemory<LatticePersistenceDecision> decisions, CancellationToken cancellationToken)
    {
        var committed = await session.CommitAsync(parts.Clock.Sequence, lastRoot, state.Encode(), decisions,
            cancellationToken).ConfigureAwait(false);
        _state = state;
        return committed;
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
            using var deadline = Deadline();
            await AdvanceAsync(candidate.Floor, deadline.Token).ConfigureAwait(false);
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
