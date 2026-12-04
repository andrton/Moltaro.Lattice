namespace Moltaro.Lattice.Measurements.Machine;

// One reason the check of the machine refuses a gate run, with the readings that show it.
internal sealed record MachineRefusal(MachineRefusalEnum Kind, string Reason);
