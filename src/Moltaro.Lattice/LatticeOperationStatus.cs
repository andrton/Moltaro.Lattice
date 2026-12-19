using Moltaro.Lattice.Access;

namespace Moltaro.Lattice;

/// <summary>
/// An independent observation of a write's outcome. Even a confirmed commit says
/// nothing about application on a child. For a dependent read, wait for the committed
/// position with <see cref="ILatticeDatabase.WaitForPositionAsync"/> on the node that reads.
/// </summary>
public sealed class LatticeOperationStatus
{
    // Admission and reply validation must agree on which decisions settle a write.
    internal static bool IsTerminalRejection(LatticeErrorEnum error) =>
        error is LatticeErrorEnum.ValidationFailed or LatticeErrorEnum.NotFound or
            LatticeErrorEnum.DuplicateKey or LatticeErrorEnum.RevisionConflict or
            LatticeErrorEnum.UniqueConstraintViolation or LatticeErrorEnum.UpdateTargetMissing;

    internal LatticeOperationStatus(
        LatticeOperationStateEnum state,
        LatticeWriteResult? result = null,
        LatticeErrorEnum? error = null,
        int? operationIndex = null,
        string? indexName = null,
        bool[]? commandChanges = null)
    {
        State = state;
        Result = result;
        Error = error;
        OperationIndex = operationIndex;
        IndexName = indexName;
        if (state == LatticeOperationStateEnum.Committed)
        {
            // The decoder and the master each transfer a fresh array to this observation.
            CommandChanges = commandChanges is { Length: > 0 } ? new ReadOnlyArray<bool>(commandChanges) : [];
        }
    }

    /// <summary>The outcome known at the time of the lookup.</summary>
    public LatticeOperationStateEnum State { get; }

    /// <summary>The original write result for a commit, otherwise null.</summary>
    public LatticeWriteResult? Result { get; }

    /// <summary>The original reason for a rejection, otherwise null.</summary>
    public LatticeErrorEnum? Error { get; }

    /// <summary>The zero-based number of the batch member that caused a rejection, if any.</summary>
    public int? OperationIndex { get; }

    /// <summary>The unique index that caused a rejection, if any.</summary>
    public string? IndexName { get; }

    /// <summary>
    /// Whether each update command changed data, in execution order across the write.
    /// Empty for a commit without commands, null unless committed.
    /// </summary>
    public IReadOnlyList<bool>? CommandChanges { get; }
}
