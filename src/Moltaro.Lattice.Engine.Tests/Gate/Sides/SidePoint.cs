using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Engine.Tests.Gate.Sides;

// What the sides held at one point of the gate: the reads they answered, the first BaseCount of them the
// same at every point and the rest made for the point; every side's digest and answers, in the order of
// SideStates.Names; how many entities the model of the fixture finds for each read; and, at the two points
// where a footprint is read, the engine at rest and what each variant of the reference held for every
// sharing probe.
internal sealed record SidePoint(
    string Name,
    IReadOnlyList<ReadRequest> Requests,
    int BaseCount,
    IReadOnlyList<string> Digests,
    IReadOnlyList<IReadOnlyList<ReadAnswer>> Answers,
    IReadOnlyList<int> Expected,
    EngineRest? Rest,
    IReadOnlyList<TextSharing> Sharing);
