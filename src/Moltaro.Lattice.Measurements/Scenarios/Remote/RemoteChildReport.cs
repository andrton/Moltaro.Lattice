namespace Moltaro.Lattice.Measurements.Scenarios.Remote;

// What a child in a process of its own reports when asked (RemoteChild.Report): the sequence it has
// applied, whether it is connected to its master, and the managed bytes and the processor time its
// process has used since it started.
internal readonly record struct RemoteChildReport(long Applied, bool Connected, long Allocated, TimeSpan Processor);
