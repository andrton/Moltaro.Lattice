using System.Diagnostics;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The handles of this process, for a test that compares counts of them. One collection is not enough before a count: it only
// runs the finalizer of a thread that has ended, whose object keeps the event its monitor may have got until the next one.
// In a test that reads on threads of its own up to 42 events went only with the second collection (Windows x64).
internal static class HandlesAtRest
{
    // More than a process at rest needs, for one that never is.
    private const int MostCollections = 10;

    // Once a collection has taken no handle any more; the first one is always followed by another.
    public static int Count()
    {
        var count = int.MaxValue;
        for (var collection = 0; collection < MostCollections; collection++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var left = CountNow();
            if (left >= count)
            {
                break;
            }

            count = left;
        }

        return count;
    }

    private static int CountNow()
    {
        using var process = Process.GetCurrentProcess();
        return process.HandleCount;
    }
}
