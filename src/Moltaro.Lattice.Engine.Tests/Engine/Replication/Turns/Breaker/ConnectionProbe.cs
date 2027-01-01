using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Children;
using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;

// Probes of the breaker: what the listener of a master runs (its connections) and how far their streams have
// arrived, reached by reflection, and weak references to a connection and to the arrays it holds, so that a probe
// can state that nothing keeps them alive once the connection has ended. No strong reference leaves this class.
internal static class ConnectionProbe
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    // The structures of a connection on a master that report arrays (HeldInventory.Structures). The import of the
    // write executor, which WriteExecutor reports as its own, is not memory of a connection.
    private static readonly string[] Structures = ["FrameConnection", "MessageAssembler", "BlockImport", "RootFramer", "TransferBuffer"];

    public static int Count(EngineDatabase master) => Connections(master).Length;

    // The listener runs no connection and the master holds no array of one. The arrays alone do not say that a
    // connection has ended: its run releases their charge after they leave the inventory (FrameConnection.ReleaseBacking).
    public static bool NoneHeld(EngineDatabase master) =>
        Count(master) == 0 && !master.InspectHeld().Arrays.Any(array => Structures.Contains(array.Owner));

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
            var frames = Frames(connection);

            weak.Add(new WeakReference(connection));
            weak.Add(new WeakReference(frames));
            weak.Add(new WeakReference(frames.ReceiveArray));
        }

        return weak;
    }

    // The bytes the master has received and not taken, over every connection the listener runs. While the reading pauses
    // they only grow, until the room of the buffer is full (FrameConnection.ReceiveAheadAsync).
    public static long Unread(EngineDatabase master) => Connections(master).Sum(connection => Unread(Frames(connection)));

    public static int Unread(FrameConnection frames) => PlaceOf(frames, "_end") - PlaceOf(frames, "_start");

    // How many frames the master has taken, over every connection the listener runs.
    public static ulong Taken(EngineDatabase master) =>
        Connections(master).Aggregate(0UL, (sum, connection) => sum + (ulong)typeof(FrameConnection).GetField("_expected", Private)!.GetValue(Frames(connection))! - 1);

    // Whether some connection of the listener has ended (ChildConnection._ended).
    public static bool AnyEnded(EngineDatabase master) =>
        Connections(master).Any(connection => (bool)typeof(ChildConnection).GetField("_ended", Private)!.GetValue(connection)!);

    // The listener runs one connection, and it has not ended. A connection that ends says so at once and leaves the listener
    // later, on a thread of its own, so the two looks in this order miss no end.
    public static void ExpectOneStands(EngineDatabase master)
    {
        Assert.False(AnyEnded(master), "The master has ended a connection that should still stand.");
        Assert.Equal(1, Count(master));
    }

    // Whether the close of the master drains the connections of the listener: it tells each to finish
    // (ChildConnection.FinishAsync) once it has armed the bound of the drain (ChildListener.StopAsync).
    public static bool Drains(EngineDatabase master) =>
        Connections(master).All(connection => ((CancellationTokenSource)typeof(ChildConnection).GetField("_finishing", Private)!.GetValue(connection)!).IsCancellationRequested);

    // Whether some connection of the listener counts towards the end of its pause: its reading pauses and a send of the
    // master waits for the child (ReadingPause.Grows).
    public static bool AnyPauseGrows(EngineDatabase master) =>
        Connections(master).Any(connection => Grows((ReadingPause)typeof(ChildConnection).GetField("_pause", Private)!.GetValue(connection)!));

    // Under the lock of the pause, which holds it until its timer is armed: a test moves the clock once the count grows.
    public static bool Grows(ReadingPause pause)
    {
        lock ((Lock)typeof(ReadingPause).GetField("_gate", Private)!.GetValue(pause)!)
        {
            return pause.Grows;
        }
    }

    // Whether the tail leaves the time from now on out of the age of what some child owes (DeliveryTail.StopReading).
    public static bool LeavesOutTheTime(EngineDatabase master)
    {
        var tail = master.Parts!.Delivery!;
        lock (tail.Writes)
        {
            return CursorsOf(tail).Any(cursor => cursor.UnreadSince is not null);
        }
    }

    // What the tail holds for each child, connected or lost: how far the child has confirmed, and how far it was sent.
    public static IReadOnlyList<(ulong Acknowledged, ulong Sent, bool Loads, bool IsLost)> Places(EngineDatabase master)
    {
        var tail = master.Parts!.Delivery!;
        lock (tail.Writes)
        {
            return [.. CursorsOf(tail).Select(cursor => (cursor.Acknowledged, cursor.Sent, cursor.Loading, cursor.LostAt is not null))];
        }
    }

    // Whether some child still loads for the master: no age counts against it, or the deadline of its sends rests, which
    // goes on just after the age does (ChildConnection.Acknowledge).
    public static bool AnyLoads(EngineDatabase master) =>
        Places(master).Any(place => place.Loads) || Connections(master).Any(connection => Rests(DeadlineOf(Frames(connection))));

    // Under the lock of the deadline, which holds it until its timer is armed again.
    private static bool Rests(PeerDeadline deadline)
    {
        lock ((Lock)typeof(PeerDeadline).GetField("_gate", Private)!.GetValue(deadline)!)
        {
            return (bool)typeof(PeerDeadline).GetField("_suspended", Private)!.GetValue(deadline)!;
        }
    }

    private static PeerDeadline DeadlineOf(FrameConnection frames) =>
        (PeerDeadline)typeof(FrameConnection).GetField("_sendDeadline", Private)!.GetValue(frames)!;

    // Every weak reference is dead after a full collection.
    public static void ExpectCollected(List<WeakReference> weak, TimeSpan? bound = null)
    {
        Assert.NotEmpty(weak);

        var deadline = DateTime.UtcNow + (bound ?? Bound);

        while (weak.Any(reference => reference.IsAlive) && DateTime.UtcNow < deadline)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.All(weak, reference => Assert.False(reference.IsAlive, $"A {reference.Target?.GetType().Name} of an ended connection is still reachable."));
    }

    // Under the lock of the writes.
    private static List<DeliveryCursor> CursorsOf(DeliveryTail tail) =>
        (List<DeliveryCursor>)typeof(DeliveryTail).GetField("_cursors", Private)!.GetValue(tail)!;

    private static int PlaceOf(FrameConnection frames, string field) =>
        (int)typeof(FrameConnection).GetField(field, Private)!.GetValue(frames)!;

    public static FrameConnection Frames(ChildConnection connection) =>
        (FrameConnection)typeof(ChildConnection).GetField("_connection", Private)!.GetValue(connection)!;

    // Whether the connection has taken the first frame of a request, also when that waits for memory (RequestReceiver._lastId).
    // To be read on the flow of the connection that receives.
    public static bool HasTakenARequest(ChildConnection connection) =>
        typeof(ChildConnection).GetField("_requests", Private)!.GetValue(connection) is RequestReceiver requests
        && (ulong)typeof(RequestReceiver).GetField("_lastId", Private)!.GetValue(requests)! != 0;

    public static ChildConnection[] Connections(EngineDatabase master)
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
