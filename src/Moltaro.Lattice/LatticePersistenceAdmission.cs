namespace Moltaro.Lattice;

/// <summary>The permanent binding of a retained operation to its original request and retry window.</summary>
/// <param name="OperationId">Identifies the whole write, including a batch.</param>
/// <param name="Fingerprint">Exactly 32 bytes identifying the request.</param>
/// <param name="AdmittedAt">UTC instant of first admission.</param>
/// <param name="ExpiresAt">UTC deadline for starting effects. Repeating the request never extends it.</param>
public readonly record struct LatticePersistenceAdmission(
    LatticeOperationId OperationId, ReadOnlyMemory<byte> Fingerprint,
    DateTimeOffset AdmittedAt, DateTimeOffset ExpiresAt);
