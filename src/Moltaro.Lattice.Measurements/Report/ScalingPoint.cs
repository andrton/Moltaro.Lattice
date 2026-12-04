namespace Moltaro.Lattice.Measurements.Report;

// The total reads a second of the read mix in closed loop at one number of reader threads, in one round
// of the scaling, from 1.
internal readonly record struct ScalingPoint(int Round, int Threads, double ReadsPerSecond);
