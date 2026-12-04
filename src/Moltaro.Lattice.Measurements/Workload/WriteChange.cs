using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Measurements.Workload;

// One logical root change of the write trace: the entity of the type and key given, either assigned
// one field, when Field is set, with Value, or saved whole, when Record is set.
internal sealed record WriteChange(string EntityType, object Key, string? Field, object? Value, LatticeRecord? Record);
