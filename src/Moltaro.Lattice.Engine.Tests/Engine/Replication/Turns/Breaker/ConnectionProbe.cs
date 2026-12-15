using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker: what the listener of a master runs (its connections), reached by reflection, and weak
// references to a connection and to the arrays it holds, so that a probe can state that nothing keeps them
// alive once the connection has ended. No strong reference leaves this class.
internal static class ConnectionProbe
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    public static int Count(EngineDatabase master) => Connections(master).Length;

    // Waits until the listener runs no connection.
    public static Task NoneAsync(EngineDatabase master) =>
        Eventually.HoldsAsync(() => Count(master) == 0, "The listener still runs a connection.");

    // Weak references to every connection the listener runs, its frame connection and the arrays the frame
    // connection holds now.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static List<WeakReference> Weak(EngineDatabase master)
    {
        var weak = new List<WeakReference>();

        foreach (var connection in Connections(master))
        {
            var frames = (FrameConnection)typeof(ChildConnection).GetField("_connection", Private)!.GetValue(connection)!;

            weak.Add(new WeakReference(connection));
            weak.Add(new WeakReference(frames));
            weak.Add(new WeakReference(frames.ReceiveArray));
        }

        return weak;
    }

    // Whether some connection of the listener has ended (ChildConnection._ended).
    public static bool AnyEnded(EngineDatabase master) =>
        Connections(master).Any(connection => (bool)typeof(ChildConnection).GetField("_ended", Private)!.GetValue(connection)!);

    // Every weak reference is dead after a full collection.
    public static void ExpectCollected(List<WeakReference> weak)
    {
        Assert.NotEmpty(weak);

        var deadline = DateTime.UtcNow + Bound;

        while (weak.Any(reference => reference.IsAlive) && DateTime.UtcNow < deadline)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.All(weak, reference => Assert.False(reference.IsAlive, $"A {reference.Target?.GetType().Name} of an ended connection is still reachable."));
    }

    private static ChildConnection[] Connections(EngineDatabase master)
    {
        var listener = typeof(EngineDatabase).GetField("_listener", Private)!.GetValue(master);

        if (listener is null)
        {
            return [];
        }

        var gate = (Lock)typeof(ChildListener).GetField("_lock", Private)!.GetValue(listener)!;
        var connections = (IDictionary)typeof(ChildListener).GetField("_connections", Private)!.GetValue(listener)!;

        lock (gate)
        {
            return [.. connections.Keys.Cast<ChildConnection>()];
        }
    }
}
