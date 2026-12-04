namespace Moltaro.Lattice.Measurements.Host;

// The processor times of the whole machine since it started, in the units of the platform that reported
// them: the time its processors were idle and the time they were counted in all. The busy time of an
// interval is the growth of Total less the growth of Idle.
internal readonly record struct ProcessorTimes(ulong Idle, ulong Total);
