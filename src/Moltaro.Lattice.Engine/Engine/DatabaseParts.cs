using Moltaro.Lattice.Engine.Child.Loading;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Maintenance;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine;

// The data of one load, what writes it and what protects its reads, made together by EngineDatabase.BuildLoad
// and reached as one object (OpenInstance.Parts): a part added here is let go of with the others, at the close and when a
// child loads again, so that an instance holds none of them then, nor the managed memory of the root entries, the indexes
// and the text table. Every reference is fixed once made. What outlives a load is in OpenInstance and EngineDatabase.
internal sealed class DatabaseParts
{
    public required LatticeSchema Schema { get; init; }

    public required Arena Arena { get; init; }

    public required RootTable Roots { get; init; }

    public required RetiredMemory Retired { get; init; }

    public required PositionClock Clock { get; init; }

    // The protection of the reads of this data.
    public required ReadEpochs Epochs { get; init; }

    // The lock of the writes of the instance, the same for every load of it, under which the data changes; the
    // counters and the drain take it as well (Writes.WriteCoordinator).
    public required Lock Writes { get; init; }

    public required WriteCoordinator Coordinator { get; init; }

    // Where prepared changes become visible, for the writes of a master and for what a child applies alike.
    public required ChangePublisher Publisher { get; init; }

    // The tail of the transactions a master holds for its children; on a child it never retains.
    public required DeliveryTail Delivery { get; init; }

    public required EntityTables Tables { get; init; }

    // The automatic maintenance of this data: its cursors name places of this arena.
    public required AutomaticMaintenance Maintenance { get; init; }

    // On a child: what places the roots of this load and applies the transactions after them; null on a master.
    public required ReceivedChanges? Received { get; init; }
}
