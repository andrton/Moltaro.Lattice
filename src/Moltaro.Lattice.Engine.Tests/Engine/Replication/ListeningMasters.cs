using System.Collections.Concurrent;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Load;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

// The masters the helpers of the tests opened, by the address each listens at, so that the failed open of a child can say
// what its master has of it (ReplicationNodes).
internal static class ListeningMasters
{
    // Static because the address is all that the open of a child knows of its master. The references are weak, so that no
    // database is kept.
    private static readonly ConcurrentDictionary<Uri, WeakReference<EngineDatabase>> Masters = new();

    // A test that failed may hold a lock of the master for good.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    public static void Add(EngineDatabase master)
    {
        if (master.ListenUri is { } address)
        {
            Masters[address] = new WeakReference<EngineDatabase>(master);
        }
    }

    // It is read when the open has failed, and what cannot be read is said in its place: the failure stays the one told.
    public static async Task<string> DescribeAsync(Uri address)
    {
        // The system can have given the port of a closed one to anybody since.
        if (!Masters.TryGetValue(address, out var known) || !known.TryGetTarget(out var master) || master.State == LatticeDatabaseStateEnum.Closed)
        {
            return $"No master the tests know listens at {address}: a relay stands between the two, the test opened its master in a way of its own, or its master has closed.";
        }

        try
        {
            return $"Its master at {address} is {await OwnThread.Run(() => Describe(master)).WaitAsync(Patience)}";
        }
        catch (Exception exception)
        {
            return $"Its master at {address} could not be read: {exception.GetType().Name}: {exception.Message}";
        }
    }

    private static string Describe(EngineDatabase master)
    {
        if (master.State != LatticeDatabaseStateEnum.Ready)
        {
            return $"{master.State}.";
        }

        var memory = master.InspectHeld();
        var held = memory.Arrays.Where(array => array.Owner is nameof(FrameConnection) or nameof(RootFramer) or nameof(TransferBuffer)).ToArray();

        // Each connection reports what it received into and what it sends from, both smaller than a frame until its turn to
        // load has its memory.
        var buffers = held.Where(array => array.Owner == nameof(FrameConnection)).Chunk(2).ToArray();
        var before = buffers.Count(pair => pair[0].Length < Protocol.MaxFrame);
        var loading = held.Count(array => array.Owner == nameof(RootFramer));
        var bytes = held.Where(array => array.ElementType == typeof(byte)).Sum(array => (long)array.Length);
        var turns = master.LoadTurns!;

        return $"Ready. Read after the failure, when a child whose open has ended may be gone already, it has {buffers.Length} connections of children: "
            + $"{before} before a turn to load or its memory, {loading} in a load and {buffers.Length - before - loading} past it. "
            + $"{turns.Waiting} wait for a turn, and {turns.Held} of {turns.Limit} turns are held. "
            + $"Their buffers hold {bytes} bytes, and {memory.Charged} of {master.Budget.Limit} bytes of the memory of the master are charged.";
    }
}
