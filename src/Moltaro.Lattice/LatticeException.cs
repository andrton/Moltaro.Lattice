namespace Moltaro.Lattice;

/// <summary>
/// A failure reported by the database. <see cref="Error"/> tells the failures apart.
/// </summary>
public class LatticeException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="error">The reason of the failure.</param>
    /// <param name="message">A description of the failure.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    public LatticeException(LatticeErrorEnum error, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
    }

    /// <summary>The reason of the failure.</summary>
    public LatticeErrorEnum Error { get; }

    /// <summary>
    /// The write's ID, or <see langword="null"/> when the write was refused before it got one;
    /// such a write never executed and can be submitted again as a new write. On
    /// <see cref="LatticeErrorEnum.IndeterminateOutcome"/>, use this ID with
    /// <see cref="ILatticeDatabase.GetOperationStatusAsync"/>. A fresh write could execute the same
    /// change twice.
    /// </summary>
    public LatticeOperationId? OperationId { get; internal set; }

    /// <summary>
    /// The position of a write the master committed when the child could not confirm
    /// local application. Do not repeat the write. Wait for this position with
    /// <see cref="ILatticeDatabase.WaitForPositionAsync"/> before later reads to see at least that position
    /// or get an explicit error.
    /// </summary>
    public LatticePosition? CommittedPosition { get; init; }

    /// <summary>
    /// Set for <see cref="LatticeErrorEnum.UniqueConstraintViolation"/>: the name of the
    /// unique index the write would have violated.
    /// </summary>
    public string? IndexName { get; init; }

    /// <summary>
    /// For <see cref="LatticeErrorEnum.UniqueConstraintViolation"/>, the primary key of the
    /// attempted write, including the failing member of a batch. It is the scalar or the full
    /// <see cref="PrimaryKey"/> with the declared types and supplied text spelling. The
    /// existing owner's key is never disclosed here. Null for other failures.
    /// </summary>
    public object? AttemptedKey { get; init; }

    /// <summary>
    /// Set when a write batch was refused because of one of its operations: the number of
    /// that operation in the order the operations were added, starting at zero.
    /// </summary>
    /// <remarks>
    /// A batch refused for its operations names one of them, in two phases: first each operation
    /// is checked against the state before the batch, in the order they were added, and the first
    /// that fails a condition of its own is named; when none does, the operation with the lowest
    /// number that would give a value of a unique index a second owner on the state the batch
    /// would leave, with the index declared first when it does so in several. A refusal for
    /// <see cref="LatticeLimitEnum.Memory"/> or <see cref="LatticeLimitEnum.RootSlots"/>
    /// names no operation.
    /// </remarks>
    public int? OperationIndex { get; init; }

    /// <summary>
    /// Set for <see cref="LatticeErrorEnum.ReadLimitExceeded"/>, the limit the read would have
    /// exceeded, and for <see cref="LatticeErrorEnum.WriteRejected"/>, the limit that refused
    /// the write.
    /// </summary>
    public LatticeLimitEnum? Limit { get; init; }
}
