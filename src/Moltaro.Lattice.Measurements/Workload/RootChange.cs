using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Measurements.Workload;

// One logical root change of the write trace or of the churn trace: the kind, the entity type and the
// primary key of the root it addresses; for an Assign the field and the value it assigns; for a Save or an
// Insert the whole record it writes.
internal sealed record RootChange(RootChangeKindEnum Kind, string EntityType, object Key, string? Field, object? Value, LatticeRecord? Record);
