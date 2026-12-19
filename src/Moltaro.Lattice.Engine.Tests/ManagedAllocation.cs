namespace Moltaro.Lattice.Engine.Tests;

// What a call allocates on this thread, measured after it ran once, for the tests of
// ManagedAllocationCollection. A call that returns a value type boxes it, which is what a record
// holds.
internal static class ManagedAllocation
{
    public static long Measure(Func<object> call)
    {
        _ = call();

        var start = GC.GetAllocatedBytesForCurrentThread();
        _ = call();

        return GC.GetAllocatedBytesForCurrentThread() - start;
    }
}
