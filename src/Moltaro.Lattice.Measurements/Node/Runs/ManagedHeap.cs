using System.Runtime;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The managed heap of a side's process as the memory gate counts it, the same way for every side: the
// finalizers that are pending run, then one forced, blocking, compacting collection of every generation
// compacts the large object heap as well, and what the heap then holds is the heap size of that
// collection without its fragmentation. The bytes a side retains are that figure taken after the side has
// settled, less the same figure taken at the baseline.
internal static class ManagedHeap
{
    // Settles the heap and returns the bytes it holds.
    public static long Settle()
    {
        GC.WaitForPendingFinalizers();

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        var collection = GC.GetGCMemoryInfo(GCKind.FullBlocking);

        return collection.HeapSizeBytes - collection.FragmentedBytes;
    }

    // The reading that the collections given settle at: collect is called until two readings in a row
    // agree, at most mostCollections times, and that reading is returned. A heap that does not settle
    // within the bound is refused with InvalidOperationException.
    public static long Settled(Func<long> collect, int mostCollections) => throw new NotSupportedException();
}
