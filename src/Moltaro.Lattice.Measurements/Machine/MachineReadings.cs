namespace Moltaro.Lattice.Measurements.Machine;

// What the driver read of the machine before a gate run: the free memory of the host and of the virtual
// machine in which the containers run, the utilization of the host's processors in each sample of the
// quiet window, from 0 to 1, oldest first, and the running containers that this run did not start.
internal sealed record MachineReadings(
    long HostAvailableBytes,
    long VirtualMachineAvailableBytes,
    IReadOnlyList<double> ProcessorUtilization,
    IReadOnlyList<string> ForeignContainers);
