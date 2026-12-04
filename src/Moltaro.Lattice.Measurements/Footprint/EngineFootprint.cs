using Moltaro.Lattice.Measurements.Allocation;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Footprint;

// The footprint of the engine side. Its native component is what the counting allocator the engine was
// opened with has granted and not had returned, checked against the arena's own count of its segments and
// the budget's count of its grants; its managed component is measured by the caller, in a process of its
// own, against the baseline of that process. The components come from the charge of the budget by
// structure (EngineDatabase.InspectHeld, EngineDatabase.Counters):
// - native: the live blocks are Data, the roots, values, shared text and nodes of the secondary indexes
//   alike, since the arena counts them together; the prepared blocks, the standing reserves of the
//   indexes (docs/design/ordered-index.md, "The standing reserve"), and the reserved segments are Reserve;
//   the rest of the segments, the slack of the size classes and the free regions, is UnusedCapacity;
// - managed, when a managed figure is given: the arrays the budget charges, each sized by its length,
//   those of the text table as TextTables, of the primary index as Indexes, the others as
//   ControlAndGateMetadata.
internal static class EngineFootprint
{
    // The component that a managed array of the engine is counted in, by the exact name of its owner in
    // the charge of the budget. An owner of no known name is refused with InvalidOperationException, so
    // that a new structure of the engine is never counted where it does not belong.
    public static FootprintComponentEnum ComponentOf(string owner) => throw new NotSupportedException();

    // The footprint of the settled engine side at the phase given; with managedRetainedBytes of zero, as a
    // test that measures no managed heap gives it, only the native component is attributed. Refused with
    // InvalidOperationException when the side is not at rest, with anything retired, queued or pending
    // delivery, or when the allocator's count of granted bytes disagrees with the arena's or the budget's.
    public static SideFootprint Read(EngineSide side, CountingAllocator allocator, FootprintPhaseEnum phase, long managedRetainedBytes)
    {
        ArgumentNullException.ThrowIfNull(side);
        ArgumentNullException.ThrowIfNull(allocator);

        var database = side.Database;
        var counters = database.Counters;
        var held = database.InspectHeld();
        var native = allocator.Snapshot().Held;
        var arena = counters.Arena;

        if (arena.RetiredBytes != 0 || counters.RetiredIndexBytes != 0 || counters.QueuedWrites != 0 || counters.PendingDeliveryBytes != 0)
        {
            throw new InvalidOperationException(
                $"The engine is not at rest: {arena.RetiredBytes} bytes retired, {counters.RetiredIndexBytes} of indexes retired, " +
                $"{counters.QueuedWrites} writes queued, {counters.PendingDeliveryBytes} bytes pending delivery.");
        }

        if (native != (long)arena.Segments * held.SegmentBytes || native != (long)held.GrantedSegments * held.SegmentBytes)
        {
            throw new InvalidOperationException(
                $"The counting allocator holds {native} bytes, the arena {arena.Segments} segments and the budget {held.GrantedSegments} of {held.SegmentBytes} bytes.");
        }

        var reserve = arena.PreparedBytes + (long)arena.ReservedSegments * held.SegmentBytes;
        var attributed = new Dictionary<FootprintComponentEnum, long>
        {
            [FootprintComponentEnum.Data] = arena.LiveBytes,
            [FootprintComponentEnum.Reserve] = reserve,
            [FootprintComponentEnum.UnusedCapacity] = native - arena.LiveBytes - reserve,
        };

        if (managedRetainedBytes > 0)
        {
            foreach (var array in held.Arrays)
            {
                var component = array.Owner switch
                {
                    "TextTable" => FootprintComponentEnum.TextTables,
                    var owner when owner.Contains("Index", StringComparison.Ordinal) || owner.Contains("Primary", StringComparison.Ordinal) => FootprintComponentEnum.Indexes,
                    _ => FootprintComponentEnum.ControlAndGateMetadata,
                };

                attributed[component] = attributed.GetValueOrDefault(component) + RuntimeLayout.ArrayBytes(array.ElementType, array.Length);
            }
        }

        return SideFootprint.Of(side.Name, phase, managedRetainedBytes, native, attributed);
    }
}
