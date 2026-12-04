namespace Moltaro.Lattice.Measurements.Machine;

// The thresholds of the check of the machine before a gate run, as the manifest of the run states them:
// the free memory required beyond the sum of the limits of the containers, the window in which the
// processor has to have been quiet, the interval of its samples in that window, and the utilization of
// the whole machine, from 0 to 1, that every sample has to stay under.
internal sealed record MachineThresholds(long MemoryMarginBytes, TimeSpan QuietWindow, TimeSpan SampleInterval, double MostProcessorUtilization);
