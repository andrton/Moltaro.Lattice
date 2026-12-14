namespace Moltaro.Lattice;

/// <summary>An owned snapshot of an operation and its current durable outcome.</summary>
/// <param name="Admission">Original request binding and expiry.</param>
/// <param name="State">Pending, committed or rejected. The engine determines expiry separately.</param>
/// <param name="Sequence">Journal position for a committed operation, otherwise null.</param>
/// <param name="Outcome">Encoded result or refusal. Empty while pending.</param>
public readonly record struct LatticePersistenceReceipt(
    LatticePersistenceAdmission Admission, LatticeOperationStateEnum State,
    ulong? Sequence, ReadOnlyMemory<byte> Outcome);
