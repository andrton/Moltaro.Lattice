namespace Moltaro.Lattice.Measurements.Report;

// The report of the single-node runs: per side and phase the total and the components, the ratios against
// each text variant and the verdict of the memory gate, the latencies by class with their counts, the
// scaling, the result of the check of the machine, the image and the manifest. Bytes are written as whole
// numbers without separators, times in microseconds with one decimal.
//
// No measured figure is printed before the managed reference has been reviewed as an honest baseline:
// without releaseFigures the report writes "withheld" in place of every figure, the bytes, the ratios,
// the verdict, the latencies, the counts and the scaling alike.
internal static class GateReport
{
    public static IReadOnlyList<string> Render(GateResults results, bool releaseFigures) =>
        throw new NotSupportedException("The report of the single-node runs is not built yet.");
}
