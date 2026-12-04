namespace Moltaro.Lattice.Measurements.Machine;

// Why the check of the machine refuses a gate run.
internal enum MachineRefusalEnum
{
    // The free memory of the host does not cover the sum of the limits and the margin.
    HostMemory,

    // The free memory of the virtual machine of the containers does not cover the sum of the limits and
    // the margin.
    VirtualMachineMemory,

    // A sample of the quiet window was not under the threshold, or the samples do not cover the window.
    Processor,

    // A container that this run did not start is running.
    ForeignContainer,
}
