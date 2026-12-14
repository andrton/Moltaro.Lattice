namespace Moltaro.Lattice;

/// <summary>
/// The consistency context of related operations: the position they depend on, and how
/// long an operation may wait for a node to reach it.
/// </summary>
/// <remarks>
/// <para>
/// Pass the same session to operations that belong together, for example to everything
/// one user does. Each operation first waits until the node that serves it has applied
/// <see cref="MinPosition"/>, then runs, then moves <see cref="MinPosition"/> forward to
/// the position of its own result. A later operation therefore never sees less than an
/// earlier one did, whichever node it runs on.
/// </para>
/// <para>
/// To continue in another process, send <see cref="MinPosition"/> there as text, see
/// <see cref="LatticePosition.ToString"/>, and create a session from it.
/// </para>
/// <para>
/// A session belongs to one database history. The first read or write with a session binds
/// it to the history of that database. Waiting with a session that is not yet bound waits
/// for nothing and does not bind it; waiting with a session bound to another history fails
/// as a read with it does. Operations on a database with another history fail with
/// <see cref="LatticeErrorEnum.HistoryMismatch"/>; start a new session.
/// A session is safe to use from several threads, but it is not meant to be shared by
/// unrelated users: each would then wait for the others' writes.
/// </para>
/// </remarks>
public sealed class LatticeSession
{
    // A retry shares the original session's position under the same lock. Binding a
    // repeat never changes the identity of another write on that session.
    private readonly LatticeSession _owner;
    private readonly Lock _gate;
    private LatticePosition? _minPosition;

    /// <summary>Creates a session that does not depend on any position yet.</summary>
    public LatticeSession()
        : this(null)
    {
    }

    /// <summary>Creates a session that continues from a position obtained earlier.</summary>
    /// <param name="minPosition">
    /// The position the first operation must wait for; <see langword="null"/> for none.
    /// </param>
    /// <exception cref="ArgumentException">The position is the default value.</exception>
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

    internal LatticeOperationId? RetryOperationId { get; }

    /// <summary>
    /// Returns a separate session for repeating one write. Every write using the returned
    /// session submits the same ID. Keep using the original session for new writes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Resubmit the original inputs, including spelling, numeric representation, conditions
    /// and command order. Rebuild a submitted update or batch. A changed request fails with
    /// <see cref="LatticeErrorEnum.OperationConflict"/>. An ID from another database history
    /// fails with <see cref="LatticeErrorEnum.HistoryMismatch"/>. A repeat never extends the
    /// retry window. On <see cref="LatticeErrorEnum.OperationExpired"/>, reconcile the outcome
    /// before deciding on a new write.
    /// </para>
    /// <para>
    /// The master returns a retained commit or rejection without executing the write again.
    /// A successful repeat through a child waits for both the original commit and the
    /// incoming session position, even when that position is newer.
    /// </para>
    /// </remarks>
    /// <param name="operationId">The ID of the write to repeat.</param>
    /// <param name="session">
    /// Share this session's position and synchronization timeout. Omit for a repeat
    /// with no prior position and the database timeout.
    /// </param>
    /// <exception cref="ArgumentException">The operation ID is invalid.</exception>
    public static LatticeSession ForRetry(LatticeOperationId operationId, LatticeSession? session = null)
    {
        if (!operationId.IsValid)
        {
            throw new ArgumentException("The default value is not an operation ID.", nameof(operationId));
        }

        return new LatticeSession(operationId, session);
    }

    /// <summary>
    /// The position the next operation waits for; <see langword="null"/> while the session
    /// has no dependency. It only moves forward.
    /// </summary>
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

    /// <summary>
    /// How long one operation may wait for a node to reach <see cref="MinPosition"/>;
    /// <see langword="null"/> to use <see cref="LatticeDatabaseOptions.SynchronizationTimeout"/>
    /// of the database. The wait is always finite.
    /// </summary>
    /// <remarks>
    /// On a child it also bounds how long a write made with this session waits until the child
    /// has applied it. The time allowed to obtain the master's reply is set separately by
    /// <see cref="LatticeDatabaseOptions.SlowPeerTimeout"/>. This session timeout applies
    /// only on the node that serves the call. In particular, a write
    /// through a child does not carry it to the master, which waits for
    /// <see cref="MinPosition"/> with its own <see cref="LatticeDatabaseOptions.SynchronizationTimeout"/>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a finite positive time.</exception>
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

    /// <summary>
    /// Moves <see cref="MinPosition"/> forward to the given position. A position that is
    /// not ahead of the current one changes nothing, so results that arrive out of order
    /// never move the session back. Operations that take the session call this themselves.
    /// </summary>
    /// <param name="position">A position returned by an operation.</param>
    /// <exception cref="ArgumentException">The position is the default value.</exception>
    /// <exception cref="LatticeException">
    /// <see cref="LatticeErrorEnum.HistoryMismatch"/>: the position belongs to another
    /// database history than the session.
    /// </exception>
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
