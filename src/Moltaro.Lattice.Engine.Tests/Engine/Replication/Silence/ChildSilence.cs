using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// The silence of children towards their master: it waits SilenceTimeout for the next byte of each, and each gives a sign
// of life after Interval without a send. Both run on a clock of their own on each node
// (EngineTestInputs.ChildSilenceTime), which only the test moves; the master's holds nothing but its waits for its
// children. The children bear the silence of their master for a day, on the clock of the machine.
internal static class ChildSilence
{
    // Shared by the tests that wait for the master's deadline, for the heartbeat of a child or for what they change in the handshake.
    internal const string Pending = "A master does not end a silent child yet, and an idle child sends no heartbeat.";

    // Not the default of 30 s, which is also that of SlowPeerTimeout: a master that reads the wrong option fails.
    internal static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(21);

    // A third of the timeout.
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(7);

    internal static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    internal static LatticeDatabaseOptions MasterOptions(LatticeSchema schema, TimeSpan? timeout = null, long? memoryLimit = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = schema,
        ListenUri = MasterAndChild.Loopback,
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

    // The master waits for the next byte of so many children, each wait begun at the present time of its clock. A child
    // that has just opened owes an Applied, which begins the first wait: wait here before its first request too, or that
    // Applied can come after the request. The wait before a send of a child stands until the master has taken it: call
    // this once a reply or the like shows that it has, or after a send at a later time than the one before it.
    internal static Task MasterWaitsAsync(ControlledTime silence, int children = 1) =>
        Eventually.HoldsAsync(() => silence.TimersDueIn(SilenceTimeout) == children,
            () => $"The master waits with a deadline {SilenceTimeout} from now for the next byte of {silence.TimersDueIn(SilenceTimeout)} children, not of {children}.");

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

    // An interval passes on the master and then on its one child, which has sent the master all it owes: the child sends
    // one heartbeat, and the wait of the master begins again with it.
    internal static async Task PassAnIntervalAsync(ControlledTime masterSilence, SignsOfLife child, FrameRelay relay)
    {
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

    internal static int Heartbeats(FrameRelay relay) => relay.FromChild.Count(frame => frame.Kind == FrameKindEnum.Heartbeat);

    // The master runs so many connections: every other one has ended.
    internal static Task MasterServesAsync(EngineDatabase master, int children) =>
        Eventually.HoldsAsync(() => ConnectionProbe.Count(master) == children,
            () => $"The master serves {ConnectionProbe.Count(master)} children, not {children}.");
}
