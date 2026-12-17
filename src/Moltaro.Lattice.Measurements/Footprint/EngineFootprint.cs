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
//   by the exact name of their owner (ComponentOf): those of the text table as TextTables, of the
//   primary index and the secondary indexes as Indexes, the others as ControlAndGateMetadata.
internal static class EngineFootprint
{
    // The component that a managed array of the engine is counted in, by the exact name of its owner in
    // the charge of the budget. An owner of no known name is refused with InvalidOperationException, so
    // that a new structure of the engine is never counted where it does not belong.
    // The owners are the structures that report their arrays to InspectHeld: the arena's segments, the
    // root table, the change publisher, the retired queue and retired memory, the collection tails, the
    // engine's hash set, the import of the write executor, and those of a child and of replication, which a
    // MemoryOnly master does not hold.
    public static FootprintComponentEnum ComponentOf(string owner) => owner switch
    {
        "TextTable" => FootprintComponentEnum.TextTables,
        "PrimaryIndex" or "SecondaryIndex" or "OrderedTree" => FootprintComponentEnum.Indexes,
        "Arena" or "RootTable" or "ChangePublisher" or "RetiredQueue" or "RetiredMemory" or "CollectionTails" or "ChargedSet"
            or "HeldBudgetBacking" or "ReceivedChanges" or "BlockImport" or "TransferBuffer" or "RootFramer" or "FrameConnection"
            or "MessageAssembler" or "WriteExecutor"
            => FootprintComponentEnum.ControlAndGateMetadata,
        _ => throw new InvalidOperationException($"The engine charges arrays to the owner {owner}, which the footprint does not know."),
    };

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

        // The messages name what disagrees and never a figure: no total is shown before the figures are
        // released.
        if (arena.RetiredBytes != 0 || counters.RetiredIndexBytes != 0 || counters.QueuedWrites != 0 || counters.PendingDeliveryBytes != 0)
        {
            throw new InvalidOperationException("The engine is not at rest: something is retired, queued or pending delivery.");
        }

        if (native != (long)arena.Segments * held.SegmentBytes || native != (long)held.GrantedSegments * held.SegmentBytes)
        {
            throw new InvalidOperationException("The counting allocator, the arena and the budget count different segments.");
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
                var component = ComponentOf(array.Owner);

                attributed[component] = attributed.GetValueOrDefault(component) + RuntimeLayout.ArrayBytes(array.ElementType, array.Length);
            }
        }

        return SideFootprint.Of(side.Name, phase, managedRetainedBytes, native, attributed);
    }
}
