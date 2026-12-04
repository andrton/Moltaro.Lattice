namespace Moltaro.Lattice.Measurements.Machine;

// The check of the machine before a gate run (docs/design/performance-requirements.md, "Accepted
// measurement conditions"): free memory covers the sum of the limits of the containers with a margin,
// the processor has been quiet for a stated window, and no foreign container runs. When the check
// refuses, the run does not start: a result taken on a busy machine is neither a pass nor a failure.
//
// The decision is a function of the readings and the thresholds alone, so that it is tested with
// readings given; the driver takes the readings from the host and from the virtual machine.
internal static class MachineCheck
{
    // Every refusal the readings give against the thresholds, for containers whose memory limits add up
    // to the bytes given; none when the machine admits the run. Free memory has to reach the limits and the
    // margin on the host and in the virtual machine alike. The processor needs at least as many samples as
    // the window holds intervals, each under the threshold.
    public static MachineVerdict Decide(MachineReadings readings, MachineThresholds thresholds, long limitsBytes) =>
        throw new NotSupportedException("The check of the machine is not built yet.");
}
