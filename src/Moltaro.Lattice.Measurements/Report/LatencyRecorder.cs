using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Measurements.Report;

// The latencies of a timed run, by class. An operation is counted as offered when its scheduled start
// comes, and recorded when it ends with its outcome and the time from its scheduled start. A refused or
// uncertain operation stays in the denominator of every percentile with the time it took: a slow or
// failed operation is never discarded. A percentile is the nearest rank: the smallest recorded latency
// that at least that share of the recorded operations of the class do not exceed. Offer and Record may be
// called from any number of threads at once.
internal sealed class LatencyRecorder
{
    // The class a read of the class given is reported in.
    public static LatencyClassEnum ClassOf(ReadClassEnum read) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    // The class a call of the write trace of the kind given is reported in.
    public static LatencyClassEnum ClassOf(WriteCallKindEnum call) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    public void Offer(LatencyClassEnum latencyClass) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    public void Record(LatencyClassEnum latencyClass, OperationOutcomeEnum outcome, TimeSpan latency) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    // The figures of the class given; zero counts and zero times for a class nothing was recorded in.
    public LatencySummary Summary(LatencyClassEnum latencyClass) =>
        throw new NotSupportedException("The latency recorder is not built yet.");
}
