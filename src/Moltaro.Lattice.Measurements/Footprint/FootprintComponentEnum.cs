namespace Moltaro.Lattice.Measurements.Footprint;

// The components a retained footprint is attributed to, the same names on every side
// (docs/design/performance-requirements.md, "Accepted retained data memory target"): no component may
// disappear from the report by falling outside the ratio.
internal enum FootprintComponentEnum
{
    // The records themselves: rows, roots, their text and their collections.
    Data,

    // The primary and the secondary indexes.
    Indexes,

    // The shared text: the engine's text table, the reference's pool of shared values.
    TextTables,

    // What keeps the structures working: root tables, free lists, allocator metadata, the gates.
    ControlAndGateMetadata,

    // Capacity allocated and not used: slack of size classes, free regions, unused slots of arrays.
    UnusedCapacity,

    // The bounded free reserve a side keeps for its writes.
    Reserve,

    // What the side retains that no other component names, so that the components add up to the total.
    OtherManaged,
}
