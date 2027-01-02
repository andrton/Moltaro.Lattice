using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// The silence of children towards their master: it waits SilenceTimeout for the next byte of each, and each gives a sign
// of life after Interval without a send. Both run on a clock of their own on each node
// (EngineTestInputs.ChildSilenceTime), which only the test moves; the master's holds nothing but its waits for its
// children. The children bear the silence of their master for a day, on the clock of the machine.
internal static class ChildSilence
{
    // Not the default of 30 s, which is also that of SlowPeerTimeout: a master that reads the wrong option fails.
    internal static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(21);

    // A third of the timeout.
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(7);

    internal static LatticeDatabaseOptions MasterOptions(LatticeSchema schema, TimeSpan? timeout = null, long? memoryLimit = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = schema,
        ListenUri = LoopbackAddresses.NextListenUri(),
        MemoryLimit = memoryLimit,
        PeerSilenceTimeout = timeout ?? SilenceTimeout,
    };

    internal static LatticeDatabaseOptions ChildOptions(Uri address, TimeSpan? timeout = null, long? memoryLimit = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = address,
        MemoryLimit = memoryLimit,
        PeerSilenceTimeout = timeout ?? TimeSpan.FromDays(1),
        SynchronizationTimeout = Bound,
    };

    // The master waits for the next byte of so many children, each wait begun at the present time of its clock; the first
    // begins at the end of the load of a child. The wait before a send of a child stands until the master has taken it:
    // call this once a reply or the like shows that it has, or after a send at a later time than the one before it. A
    // child that has just opened owes an Applied, which it sends before any request.
    internal static Task MasterWaitsAsync(ControlledTime silence, int children = 1) =>
        Eventually.HoldsAsync(() => silence.TimersDueIn(SilenceTimeout) == children,
            () => $"The master waits with a deadline {SilenceTimeout} from now for the next byte of {silence.TimersDueIn(SilenceTimeout)} children, not of {children}.");

    // The same, once the master has taken so many frames from all its children, from their Hello on.
    internal static async Task MasterHasReadAsync(EngineDatabase master, ControlledTime silence, ulong frames, int children = 1)
    {
        await Eventually.HoldsAsync(() => ConnectionProbe.Taken(master) == frames, () => $"The master took {ConnectionProbe.Taken(master)} frames of its children, not {frames}.");
        await MasterWaitsAsync(silence, children);
    }

    // The master has read the first Applied of each of these children, which are made by hand and all it serves.
    internal static async Task ConfirmTheirLoadsAsync(EngineDatabase master, ControlledTime silence, params LoadedPeer[] children)
    {
        foreach (var child in children)
        {
            await child.Peer.SendAppliedAsync(master.Position.Sequence);
        }

        await Acknowledged.FirstAsync(master);
        await MasterHasReadAsync(master, silence, children.Aggregate(0UL, (sum, child) => sum + child.Peer.NextStreamSequence - 1), children.Length);
    }

    // The time a wait of the master has left passes but for a tick, and the wait goes on.
    internal static void PassAllButATick(ControlledTime silence, TimeSpan left)
    {
        silence.Advance(left - Tick);
        silence.DeliverDueTimers();
        Assert.True(silence.HasTimerDueIn(Tick), "The master does not wait for the child until a tick from now.");
    }

    internal static void PassTheLastTick(ControlledTime silence)
    {
        silence.Advance(Tick);
        silence.DeliverDueTimers();
    }

    // An interval passes on the master and then on its one child, which is ready and has sent the master all it owes, or
    // sends its first Applied now: the child sends one heartbeat, and the wait of the master begins again with it.
    internal static async Task PassAnIntervalAsync(EngineDatabase master, ControlledTime masterSilence, SignsOfLife child, FrameRelay relay)
    {
        await Acknowledged.FirstAsync(master);
        await MasterWaitsAsync(masterSilence);
        await child.CountFromTheLastSendAsync();
        var sent = relay.FromChild.Count;
        masterSilence.Advance(Interval);
        masterSilence.DeliverDueTimers();
        child.Time.Advance(Interval);
        child.Time.DeliverDueTimers();
        await Eventually.HoldsAsync(() => relay.FromChild.Count > sent, "The idle child sent nothing at the end of its interval.");
        await MasterWaitsAsync(masterSilence);
        Assert.Equal(FrameKindEnum.Heartbeat, Assert.Single(relay.FromChild.Skip(sent)).Kind);
    }

    // Those of the ready child: what comes before its first Applied is of its load.
    internal static int Heartbeats(FrameRelay relay) =>
        relay.FromChild.SkipWhile(frame => frame.Kind != FrameKindEnum.Applied).Count(frame => frame.Kind == FrameKindEnum.Heartbeat);

    // The master runs so many connections: every other one has ended.
    internal static Task MasterServesAsync(EngineDatabase master, int children) =>
        Eventually.HoldsAsync(() => ConnectionProbe.Count(master) == children,
            () => $"The master serves {ConnectionProbe.Count(master)} children, not {children}.");
}
