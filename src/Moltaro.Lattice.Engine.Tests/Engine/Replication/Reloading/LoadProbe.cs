using System.Runtime.CompilerServices;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// Weak references to what a load of a child consists of, so that a test can state that nothing keeps it alive once the
// child has loaded again (ConnectionProbe.ExpectCollected).
internal static class LoadProbe
{
    // What holds the data the child has now, and what follows its master with it. No strong reference leaves the method.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static List<WeakReference> Weak(EngineDatabase child) =>
        [.. WithoutItsTables(child), .. child.Parts!.Tables.InSchemaOrder.Select(table => new WeakReference(table))];

    // The same without the tables, which the sets keep without data until they get those of the next load.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static List<WeakReference> WithoutItsTables(EngineDatabase child)
    {
        var parts = child.Parts!;

        return
        [
            new WeakReference(parts.Arena), new WeakReference(parts.Roots), new WeakReference(parts.Retired), new WeakReference(parts.Publisher),
            new WeakReference(child.Follower), new WeakReference(child.FollowingTask),
        ];
    }
}
