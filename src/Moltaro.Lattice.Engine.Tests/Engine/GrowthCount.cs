using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Tests.Engine;

// The growths of the primary index of an entity type, counted by the switch of the engine, which arms itself again
// (EngineDatabase.ArmGrowthSwitch). A growth runs on the thread that writes, so the count is read with Volatile.
internal static class GrowthCount
{
    // Counts from now on.
    public static Func<int> From(EngineDatabase database, LatticeEntityType entityType)
    {
        var growths = 0;

        void Grew()
        {
            Interlocked.Increment(ref growths);
            database.ArmGrowthSwitch(entityType, Grew);
        }

        database.ArmGrowthSwitch(entityType, Grew);

        return () => Volatile.Read(ref growths);
    }
}
