using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Measurements.Report;

// The latencies of a timed run, by class. An operation is counted as offered when its scheduled start
// comes, and recorded when it ends with its outcome; its latency is the time from its scheduled start to
// its end, both given as times from the start of the run. A refused or uncertain operation stays in the
// denominator of every percentile with the time it took: a slow or failed operation is never discarded.
// An operation still in flight when the run ends is recorded by EndRun as uncertain, with the time from
// its scheduled start to the end of the run. A percentile is the nearest rank: the smallest recorded
// latency that at least that share of the recorded operations of the class do not exceed. Offer, Record
// and EndRun may be called from any number of threads at once.
internal sealed class LatencyRecorder
{
    // The class a read of the class given is reported in.
    public static LatencyClassEnum ClassOf(ReadClassEnum read) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    // The class a call of the write trace of the kind given is reported in.
    public static LatencyClassEnum ClassOf(WriteCallKindEnum call) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    // Counts an operation of the class as offered at its scheduled start and returns the ticket by which
    // its end is recorded.
    public long Offer(LatencyClassEnum latencyClass, TimeSpan scheduledStart) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    // Records how the operation of the ticket ended, and when.
    public void Record(long ticket, OperationOutcomeEnum outcome, TimeSpan ended) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    // Ends the run at the time given: every operation offered and not yet recorded is recorded as
    // uncertain, its latency the time from its scheduled start to the end of the run.
    public void EndRun(TimeSpan end) =>
        throw new NotSupportedException("The latency recorder is not built yet.");

    // The figures of the class given; zero counts and zero times for a class nothing was recorded in.
    public LatencySummary Summary(LatencyClassEnum latencyClass) =>
        throw new NotSupportedException("The latency recorder is not built yet.");
}
