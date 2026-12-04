namespace Moltaro.Lattice.Measurements.Report;

// What the issuing of one latency run costs and how late it comes, reported beside its figures, inside
// the container where the engine runs. How late the issuing threads woke for the scheduled starts they
// slept to, over the wake-ups they made: this lateness is inside every latency and holds the wake-up of
// the harness, pauses of the runtime and the scheduling of the container, so it is not the harness's
// alone. The processor time those threads spent outside the operations they issued and the waits before
// them, over the run time: the harness's alone, without the processor time of its sleeps and wake-ups,
// which is counted with the operations.
internal sealed record IssuingOverhead(
    long WakeUps,
    TimeSpan LatenessP50,
    TimeSpan LatenessP99,
    TimeSpan LatenessMaximum,
    TimeSpan IssuingProcessorTime,
    TimeSpan RunTime);
