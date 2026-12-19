using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Replication.Forwarding;

// One write of a request, alone or in a batch: its kind, its entity type and what it expects of the state of
// its entity.
internal readonly record struct ForwardedWrite(WriteKindEnum Kind, uint TypeId, ExpectedState? Expected);
