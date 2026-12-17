using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// The bytes of the managed arrays one structure of an instance holds, by the name it reports them under
// (EngineDatabase.InspectHeld), each sized by its length. Taken under the lock of the writes.
internal static class HeldBytes
{
    public static long Of(EngineDatabase database, string owner) =>
        database.InspectHeld().Arrays.Where(array => array.Owner == owner).Sum(array => RuntimeLayout.ArrayBytes(array.ElementType, array.Length));
}
