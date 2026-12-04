using Moltaro.Lattice.Measurements.Footprint;
using Moltaro.Lattice.Measurements.Reference;
using Moltaro.Lattice.Measurements.Sides;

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
    public static MemoryVerdict Decide(IReadOnlyList<SideFootprint> footprints)
    {
        ArgumentNullException.ThrowIfNull(footprints);

        var ratios = new List<MemoryRatio>();

        foreach (var phase in Enum.GetValues<FootprintPhaseEnum>())
        {
            var engine = Totals(footprints, Engine, phase).Max();

            foreach (var reference in References)
            {
                ratios.Add(new MemoryRatio(phase, reference, engine, Totals(footprints, reference, phase).Min()));
            }
        }

        return new MemoryVerdict(ratios);
    }

    // The side of the engine and the variants of the reference, by the names of their sides.
    private const string Engine = EngineSide.SideName;

    private static readonly string[] References = [nameof(TextVariantEnum.String), nameof(TextVariantEnum.Utf8)];

    // The totals of every run of the side at the phase; refused when there is none.
    private static List<long> Totals(IReadOnlyList<SideFootprint> footprints, string side, FootprintPhaseEnum phase)
    {
        var totals = footprints.Where(footprint => footprint.Side == side && footprint.Phase == phase).Select(footprint => footprint.TotalBytes).ToList();

        return totals.Count > 0 ? totals : throw new ArgumentException($"The footprints hold no run of {side} {phase}.", nameof(footprints));
    }
}
