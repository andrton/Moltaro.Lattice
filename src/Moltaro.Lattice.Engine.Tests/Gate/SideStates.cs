using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate;

// What the sides of LoadedSides held at the three points of the gate: their names, the engine first, the
// reads each answered, and at each point every side's digest and answers, each list in the order of Names.
// After the write trace the sides answer no reads.
internal sealed record SideStates(
    IReadOnlyList<string> Names,
    IReadOnlyList<ReadRequest> Requests,
    SidePoint AfterLoad,
    SidePoint AfterChurn,
    SidePoint AfterWrites);
