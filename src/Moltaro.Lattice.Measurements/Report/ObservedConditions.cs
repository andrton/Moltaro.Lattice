using Moltaro.Lattice.Measurements.Manifests;

namespace Moltaro.Lattice.Measurements.Report;

// What a node observed of the conditions it ran under, for the report: the run, the runtime, the
// operating system and the processors it saw, the values of its control group, memory.max,
// memory.swap.max and cpu.max as cgroup v2 writes them, null outside a control group, and the digest of
// the fixture it generated.
internal sealed record ObservedConditions(
    string Run,
    string Runtime,
    string OperatingSystem,
    int Processors,
    string? MemoryMax,
    string? SwapMax,
    string? CpuMax,
    string FixtureDigest)
{
    // Why the values of the control group differ from the limits the container was given, or null when
    // they are the limits: memory.max the memory limit, memory.swap.max no swap, and cpu.max the quota
    // of the processors over the period of 100,000 microseconds that docker sets.
    public string? Disagreement(ContainerLimits limits) => throw new NotSupportedException();
}
