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
    // the window holds intervals, and at least one, each under the threshold.
    public static MachineVerdict Decide(MachineReadings readings, MachineThresholds thresholds, long limitsBytes)
    {
        ArgumentNullException.ThrowIfNull(readings);
        ArgumentNullException.ThrowIfNull(thresholds);

        var refusals = new List<MachineRefusal>();
        var required = limitsBytes + thresholds.MemoryMarginBytes;

        if (readings.HostAvailableBytes < required)
        {
            refusals.Add(new MachineRefusal(MachineRefusalEnum.HostMemory,
                $"the host has {readings.HostAvailableBytes} bytes free, the limits and the margin need {required}"));
        }

        if (readings.VirtualMachineAvailableBytes < required)
        {
            refusals.Add(new MachineRefusal(MachineRefusalEnum.VirtualMachineMemory,
                $"the virtual machine has {readings.VirtualMachineAvailableBytes} bytes available, the limits and the margin need {required}"));
        }

        var samples = (int)(thresholds.QuietWindow.Ticks / thresholds.SampleInterval.Ticks);
        var busy = readings.ProcessorUtilization.Count(utilization => utilization >= thresholds.MostProcessorUtilization);

        // A window shorter than one interval holds no sample, and no sample shows no quiet processor.
        if (readings.ProcessorUtilization.Count == 0 || readings.ProcessorUtilization.Count < samples)
        {
            refusals.Add(new MachineRefusal(MachineRefusalEnum.Processor,
                $"{readings.ProcessorUtilization.Count} samples of the processor do not cover the quiet window of {samples}"));
        }
        else if (busy > 0)
        {
            refusals.Add(new MachineRefusal(MachineRefusalEnum.Processor,
                $"{busy} of {readings.ProcessorUtilization.Count} samples of the processor reach {thresholds.MostProcessorUtilization:P0}, at most {readings.ProcessorUtilization.Max():P1}"));
        }

        if (readings.ForeignContainers.Count > 0)
        {
            refusals.Add(new MachineRefusal(MachineRefusalEnum.ForeignContainer,
                $"containers this run did not start are running: {string.Join(", ", readings.ForeignContainers)}"));
        }

        return new MachineVerdict(refusals);
    }
}
