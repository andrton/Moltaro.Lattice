namespace Moltaro.Lattice.Engine.Writes;

// The ID covers the database history. The digest covers the supplied request.
internal readonly record struct OperationIdentity(LatticeOperationId Id, byte[] Fingerprint);
