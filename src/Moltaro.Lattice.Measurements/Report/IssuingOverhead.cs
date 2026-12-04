namespace Moltaro.Lattice.Measurements.Report;

// The harness's own cost in one latency run, reported beside its figures: how late the issuing threads
// woke for the scheduled starts they slept to, over the wake-ups they made, and the processor time those
// threads spent outside the operations they issued, over the run time, inside the container where the
// engine runs.
internal sealed record IssuingOverhead(
    long WakeUps,
    TimeSpan LatenessP50,
    TimeSpan LatenessP99,
    TimeSpan LatenessMaximum,
    TimeSpan IssuingProcessorTime,
    TimeSpan RunTime);
