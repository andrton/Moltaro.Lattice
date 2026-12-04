using Moltaro.Lattice.Measurements.Report;

namespace Moltaro.Lattice.Measurements.Node.Reports;

// The report a node writes: what it observed of the conditions it ran under, and the result of its run.
internal sealed record NodeReport<TResult>(ObservedConditions Observed, TResult Result);
