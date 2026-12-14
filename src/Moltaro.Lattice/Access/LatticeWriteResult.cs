namespace Moltaro.Lattice.Access;

/// <summary>
/// The result of a completed write, or of a completed write batch as a whole.
/// </summary>
public readonly struct LatticeWriteResult
{
    internal LatticeWriteResult(LatticePosition position, bool changed)
    {
        Position = position;
        Changed = changed;
    }

    internal LatticeWriteResult WithOperation(LatticeOperationId operationId) =>
        new(Position, Changed) { OperationId = operationId };

    /// <summary>
    /// The ID assigned before submission. A repeat with <see cref="LatticeSession.ForRetry"/>
    /// returns this same ID and the original outcome.
    /// </summary>
    public LatticeOperationId OperationId { get; private init; }

    /// <summary>
    /// The position that includes this write. The master has published it. A write through a
    /// child returns after that child has applied it. A write that changed nothing has a
    /// position of its own as well. A result obtained from a status lookup alone
    /// does not establish application on a child.
    /// </summary>
    public LatticePosition Position { get; }

    /// <summary>
    /// Whether the write changed the database. Deleting an absent key or completing an update
    /// in which every command was unchanged returns <see langword="false"/>. For a batch,
    /// this is whether any of its operations changed the database.
    /// </summary>
    public bool Changed { get; }
}
