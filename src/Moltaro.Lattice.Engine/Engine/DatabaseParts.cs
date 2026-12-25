using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine;

// The data of one load and what writes it, made together by EngineDatabase.Build and reached as one object
// (OpenInstance.Parts): a part added here is let go of with the others, so an instance kept alive after its
// close holds none of them, nor the managed memory of its root entries, its indexes and its text table. Every
// reference is fixed once made.
internal sealed class DatabaseParts
{
    public required LatticeSchema Schema { get; init; }

    public required Arena Arena { get; init; }

    public required RootTable Roots { get; init; }

    public required RetiredMemory Retired { get; init; }

    public required PositionClock Clock { get; init; }

    // The lock of the writes of the instance, under which the data changes; the counters and the drain take it as
    // well (Writes.WriteCoordinator).
    public required Lock Writes { get; init; }

    public required WriteCoordinator Coordinator { get; init; }

    // Where prepared changes become visible, for the writes of a master and for what a child applies alike.
    public required ChangePublisher Publisher { get; init; }

    // The tail of the transactions a master holds for its children; on a child it never retains.
    public required DeliveryTail Delivery { get; init; }

    public required EntityTables Tables { get; init; }
}
