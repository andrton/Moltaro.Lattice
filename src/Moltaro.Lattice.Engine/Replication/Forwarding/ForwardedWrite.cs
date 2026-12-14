using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Replication.Forwarding;

// One write, alone or in a batch. The dependency belongs to the whole request.
internal readonly record struct ForwardedWrite(WriteKindEnum Kind, uint TypeId, LatticeRevision? ExpectedRevision);
