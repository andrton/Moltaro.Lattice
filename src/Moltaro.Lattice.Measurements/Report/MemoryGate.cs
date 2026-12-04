using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Measurements.Report;

// The decision of the memory gate G1 (docs/design/performance-requirements.md, "Accepted retained data
// memory target"): the engine keeps the reference data in at most 75% of the memory of the optimized
// managed reference. The criterion was fixed before any figure was read: the engine has to be within it
// against each text variant of the reference, String and Utf8, after load and after churn. Of several
// runs the engine's largest total is taken and each variant's smallest, so that the spread of the runs
// never turns into a pass.
internal static class MemoryGate
{
    public const int MostEnginePercent = 75;

    // The verdict of the footprints given, which hold every run of the sides engine, String and Utf8 at
    // both phases: four ratios, the phases in order and String before Utf8 in each. Footprints without one
    // of the three sides at one of the phases are refused with ArgumentException.
    public static MemoryVerdict Decide(IReadOnlyList<SideFootprint> footprints) =>
        throw new NotSupportedException("The verdict of the memory gate is not built yet.");
}
