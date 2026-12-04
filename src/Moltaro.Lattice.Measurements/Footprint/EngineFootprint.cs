using Moltaro.Lattice.Measurements.Scenarios.StorageChurn;
using Moltaro.Lattice.Measurements.Sides;

namespace Moltaro.Lattice.Measurements.Footprint;

// The footprint of the engine side. Its native component is what the counting allocator the engine was
// opened with has granted and not had returned, checked against the arena's own count of its segments and
// the budget's count of its grants; its managed component is measured by the caller, in a process of its
// own, against the baseline of that process. The components come from the charge of the budget by
// structure (EngineDatabase.InspectHeld, EngineDatabase.Counters).
internal static class EngineFootprint
{
    // The footprint of the settled engine side at the phase given. Refused with InvalidOperationException
    // when the side is not at rest, with anything retired, prepared, queued or pending delivery, or when
    // the allocator's count of granted bytes disagrees with the arena's.
    public static SideFootprint Read(EngineSide side, ChurnLedger allocator, FootprintPhaseEnum phase, long managedRetainedBytes) =>
        throw new NotSupportedException("The footprint of the engine is not built yet.");
}
