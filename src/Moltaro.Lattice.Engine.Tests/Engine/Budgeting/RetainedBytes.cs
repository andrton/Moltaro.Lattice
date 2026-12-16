namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting;

// What a forced, blocking and compacting full collection finds live, once the finalizers the collection before it
// queued have run (GC.GetGCMemoryInfo of that last full blocking collection). GC.GetTotalMemory also counts what the
// layout of the heap leaves: with a pinned object holding a gap it read up to about 210 KB less after a compacting
// collection than after a sweeping one with the same live bytes, and at times the allocation context of a thread.
internal static class RetainedBytes
{
    public static long Measure()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetGCMemoryInfo(GCKind.FullBlocking).PromotedBytes;
    }
}
