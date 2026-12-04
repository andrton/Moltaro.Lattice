namespace Moltaro.Lattice.Measurements.Report;

// The verdict of the memory gate G1: one ratio for every variant of the reference at every phase; the
// gate passes only when every ratio passes.
internal sealed record MemoryVerdict(IReadOnlyList<MemoryRatio> Ratios)
{
    public bool Passed => Ratios.All(ratio => ratio.Passed);
}
