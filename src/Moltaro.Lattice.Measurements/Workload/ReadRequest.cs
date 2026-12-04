namespace Moltaro.Lattice.Measurements.Workload;

// One read of the read mix, in plain values that every side of the comparison turns into its own call:
// the engine into a read of a set by name or a search of a named index, the managed reference into a
// lookup of its own maps.
// - Identifier and View: Identifier is the primary key, an Int64 or, for a setting, a String; Missing
//   says that no entity of the fixture has it.
// - ExactIndex: Index names the declared index, First holds the value of its first field and Second,
//   for a compound index, the value of its second.
// - Range: Index names the declared index; First, when set, the value of its leading field, and From,
//   when set, the inclusive lower bound of the field after it. At most Limit entities are returned, in
//   the order of the index.
internal readonly record struct ReadRequest(
    ReadClassEnum Class,
    string EntityType,
    object? Identifier,
    string? Index,
    string? First,
    string? Second,
    string? From,
    bool Missing)
{
    // The most entities a range read returns; no other class has a limit.
    public int? Limit => Class == ReadClassEnum.Range ? ReadMix.RangeLimit : null;
}
