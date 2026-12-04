using System.Runtime;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The managed heap of a side's process as the memory gate counts it, the same way for every side and for
// the baseline. One collection step is a forced, blocking, compacting collection of every generation that
// compacts the large object heap as well, then the finalizers that collection found pending run, then the
// same collection again, which takes what they released; its reading is the heap size of that last
// collection without its fragmentation. A finalizer may release more objects with finalizers of their
// own, so the steps repeat until two readings in a row agree, at most the bound the manifest gives
// (Runs.MostSettleCollections); a heap that has not settled by then fails the run, because a reading that
// still moves is not a footprint. The bytes a side retains are the settled reading after the side has
// settled, less the settled reading of the baseline.
internal static class ManagedHeap
{
    // Settles the heap within the bound given and returns the bytes it holds.
    public static long Settle(int mostCollections) => Settled(CollectionStep, mostCollections);

    // The reading that the collections given settle at: collect is called until two readings in a row
    // agree, at most mostCollections times, and that reading is returned. A heap that does not settle
    // within the bound is refused with InvalidOperationException.
    public static long Settled(Func<long> collect, int mostCollections)
    {
        ArgumentNullException.ThrowIfNull(collect);
        ArgumentOutOfRangeException.ThrowIfLessThan(mostCollections, 2);

        var previous = collect();

        for (var collections = 1; collections < mostCollections; collections++)
        {
            var reading = collect();

            if (reading == previous)
            {
                return reading;
            }

            previous = reading;
        }

        throw new InvalidOperationException($"The managed heap did not settle within {mostCollections} collections: two readings in a row never agreed.");
    }

    private static long CollectionStep()
    {
        Collect();
        GC.WaitForPendingFinalizers();
        Collect();

        var collection = GC.GetGCMemoryInfo(GCKind.FullBlocking);

        return collection.HeapSizeBytes - collection.FragmentedBytes;
    }

    private static void Collect()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
