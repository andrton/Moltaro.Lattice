using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Writes;

// Only live attempts are kept in the master. A retry can occupy the ID
// before its fingerprint is verified. Only a matching request may share
// its answer. Under Writes, admission confirmation changes the visible
// state from Unknown to Pending.
internal sealed class DurableAttempt(PendingWrite write, OperationIdentity identity, bool lookup)
{
    private TaskCompletionSource<OperationAnswer>? _joined;

    public PendingWrite Write => write;
    public OperationIdentity Identity => identity;
    public bool Lookup { get; } = lookup;
    public LatticePersistenceReceipt? Receipt { get; set; }
    public Exception? Failure { get; set; }
    public long Expires { get; set; }

    public bool CanJoin(OperationIdentity other)
    {
        if (other.Fingerprint.AsSpan().SequenceEqual(identity.Fingerprint))
        {
            return true;
        }

        // A confirmed receipt may belong to the new caller if the first
        // retry supplied a different request. Resolve it after that retry.
        if (Expires == 0 || Receipt is { } receipt && receipt.Admission.Fingerprint.Span.SequenceEqual(other.Fingerprint))
        {
            return false;
        }

        throw Conflict();
    }

    public ValueTask<OperationAnswer> Join()
    {
        _joined ??= new TaskCompletionSource<OperationAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        return new ValueTask<OperationAnswer>(_joined.Task);
    }

    public void CheckFingerprint(ReadOnlySpan<byte> fingerprint)
    {
        if (!fingerprint.SequenceEqual(identity.Fingerprint))
        {
            throw Conflict();
        }
    }

    private static LatticeException Conflict() => new(LatticeErrorEnum.OperationConflict,
        "The operation ID was already used for a different request.");

    public OperationAnswer Answer()
    {
        if (write.Failure is LatticeException failure && LatticeOperationStatus.IsTerminalRejection(failure.Error))
        {
            return new OperationAnswer(default(LatticeWriteResult).WithOperation(identity.Id), default,
                failure.Error, failure.OperationIndex, failure.IndexName);
        }

        return new OperationAnswer(write.Outcome, write.Updates, default, null, null, Transient: write.Failure);
    }

    public void Complete(TimeProvider time)
    {
        if (write.Failure is LatticeException refusal)
        {
            refusal.OperationId = identity.Id;
        }

        if (_joined is not null)
        {
            var answer = Answer();
            _joined.SetResult(answer with
            {
                CompletedAt = time.GetTimestamp(),
                JoinedKey = answer.IndexName is not null && answer.Member is null ? write.Key.AttemptedKey() : null,
            });
        }
    }
}
