namespace Moltaro.Lattice.Measurements.Node.Reports;

// The report of one memory run: the side it measured and its points after load and after churn.
internal sealed record MemoryReport(string Side, IReadOnlyList<MemoryPoint> Points);
