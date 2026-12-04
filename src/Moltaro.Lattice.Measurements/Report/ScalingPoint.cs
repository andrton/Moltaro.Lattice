namespace Moltaro.Lattice.Measurements.Report;

// The total reads a second of the read mix in closed loop at one number of reader threads.
internal readonly record struct ScalingPoint(int Threads, double ReadsPerSecond);
