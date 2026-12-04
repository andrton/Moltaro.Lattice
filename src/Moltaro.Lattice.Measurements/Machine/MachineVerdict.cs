namespace Moltaro.Lattice.Measurements.Machine;

// The decision of the check of the machine: a gate run starts only when there is no refusal.
internal sealed record MachineVerdict(IReadOnlyList<MachineRefusal> Refusals)
{
    public bool Admitted => Refusals.Count == 0;
}
