using Moltaro.Lattice.Measurements.Footprint;

namespace Moltaro.Lattice.Measurements.Node.Reports;

// What a memory run reports of its side at one phase, as the node writes it for the driver: the managed
// bytes retained beyond the baseline, the native bytes granted, GC.GetTotalMemory beyond its own baseline
// beside them, the components of the footprint, and the totals of the process. The digest of the side
// was equal to the fixture's, or the run would have failed.
internal sealed record MemoryPoint(
    FootprintPhaseEnum Phase,
    long ManagedRetainedBytes,
    long NativeGrantedBytes,
    long TotalMemoryBytes,
    IReadOnlyList<FootprintComponent> Components,
    ProcessTotals Totals)
{
    // The footprint of the side named at this point, attributed as the node attributed it.
    public SideFootprint Footprint(string side)
    {
        var attributed = Components
            .Where(component => component.Kind != FootprintComponentEnum.OtherManaged)
            .ToDictionary(component => component.Kind, component => component.Bytes);

        return SideFootprint.Of(side, Phase, ManagedRetainedBytes, NativeGrantedBytes, attributed);
    }
}
