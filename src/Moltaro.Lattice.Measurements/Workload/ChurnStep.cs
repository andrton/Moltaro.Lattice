using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Measurements.Workload;

// One step of the churn trace: the kind, the entity type and the primary key of the root it addresses,
// and for a Replace or an Insert the whole record it writes.
internal sealed record ChurnStep(ChurnStepKindEnum Kind, string EntityType, object Key, LatticeRecord? Record);
