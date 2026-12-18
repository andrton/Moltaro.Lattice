namespace Moltaro.Lattice;

// What the engine carries with a write: the operation ID it repeats, and on a master the position a
// forwarded write is ordered after. No public member takes it
// (docs/decisions/session-consistency.md, "No session object").
internal sealed class LatticeSession
{
    // A retry shares the original session's position under the same lock. Binding a
    // repeat never changes the identity of another write on that session.
    private readonly LatticeSession _owner;
    private readonly Lock _gate;
    private LatticePosition? _minPosition;

    public LatticeSession()
        : this(null)
    {
    }

    public LatticeSession(LatticePosition? minPosition)
    {
        if (minPosition is { IsValid: false })
        {
            throw new ArgumentException("The default value is not a position. Pass null for a session without a position.", nameof(minPosition));
        }

        _owner = this;
        _gate = new Lock();
        _minPosition = minPosition;
    }

    private LatticeSession(LatticeOperationId operationId, LatticeSession? session)
    {
        _owner = session?._owner ?? this;
        _gate = session?._gate ?? new Lock();
        SynchronizationTimeout = session?.SynchronizationTimeout;
        RetryOperationId = operationId;
    }

    public LatticeOperationId? RetryOperationId { get; }

    // The carrier of a repeat: every write given it submits the ID of the write it repeats.
    public static LatticeSession ForRetry(LatticeOperationId operationId, LatticeSession? session = null)
    {
        if (!operationId.IsValid)
        {
            throw new ArgumentException("The default value is not an operation ID.", nameof(operationId));
        }

        return new LatticeSession(operationId, session);
    }

    public LatticePosition? MinPosition
    {
        get
        {
            lock (_gate)
            {
                return _owner._minPosition;
            }
        }
    }

    public TimeSpan? SynchronizationTimeout
    {
        get;
        init
        {
            if (value is { } timeout && !LatticeDatabaseOptions.IsFiniteTimeout(timeout))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The synchronization timeout must be finite and positive.");
            }

            field = value;
        }
    }

    // Moves MinPosition forward; a position not ahead of it changes nothing, and one of another
    // history is HistoryMismatch.
    public void Advance(LatticePosition position)
    {
        if (!position.IsValid)
        {
            throw new ArgumentException("The default value is not a position.", nameof(position));
        }

        lock (_gate)
        {
            if (_owner._minPosition is not { } current)
            {
                _owner._minPosition = position;
                return;
            }

            if (current.History != position.History)
            {
                throw new LatticeException(
                    LatticeErrorEnum.HistoryMismatch,
                    "The position belongs to another database history than the session. Start a new session.");
            }

            if (position.Sequence > current.Sequence)
            {
                _owner._minPosition = position;
            }
        }
    }
}
