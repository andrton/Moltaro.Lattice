using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;

// A master that waits SilenceTimeout for the next byte of each child, and its children, which give it a sign of life after
// Interval without a send. Both run on the clock of silence of their node (EngineTestInputs.SilenceTime), which only the
// test moves. The children bear the silence of their master for a day, so that it sends them no heartbeat meanwhile.
internal static class ChildSilence
{
    // Shared by the tests that wait for the master's deadline and for the heartbeat of a child.
    internal const string Pending = "A master does not end a silent child yet, and an idle child sends no heartbeat.";

    // An idle sender of a master looks at its work once a minute at the latest, on the same clock. With these figures no
    // such wake falls together with the deadline of a child, so a timer due a SilenceTimeout from now is a wait for a child.
    internal static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(21);

    internal static readonly TimeSpan Interval = SilenceTimeout / 3;

    internal static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    internal static LatticeDatabaseOptions MasterOptions(LatticeSchema schema, TimeSpan? timeout = null) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        Schema = schema,
        ListenUri = MasterAndChild.Loopback,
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

    // The master waits for the next byte of so many children, each wait begun at the present time of its clock: a clock
    // the test moves from here on moves within them.
    internal static Task MasterWaitsAsync(ControlledTime silence, int children = 1) =>
        Eventually.HoldsAsync(() => silence.TimersDueIn(SilenceTimeout) == children,
            () => $"The master waits with a deadline {SilenceTimeout} from now for the next byte of {silence.TimersDueIn(SilenceTimeout)} children, not of {children}.");

    // The child has sent everything it owes and counts from now until its next sign of life.
    internal static async Task ChildIsIdleAsync(ControlledTime silence, FrameRelay relay)
    {
        await Eventually.HoldsAsync(() => Acknowledged.By(relay).Length > 0, "The child did not acknowledge its readiness position.");
        await Eventually.HoldsAsync(() => silence.HasTimerDueIn(Interval), "The idle child has set no time for a sign of life.");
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

    // An interval passes on both nodes, on the master first: the idle child sends one heartbeat at its end and nothing
    // before, and the wait of the master begins again with it.
    internal static async Task PassAnIntervalAsync(ControlledTime masterSilence, ControlledTime childSilence, FrameRelay relay)
    {
        await ChildIsIdleAsync(childSilence, relay);
        masterSilence.Advance(Interval);
        masterSilence.DeliverDueTimers();
        var sent = relay.FromChild.Count;
        childSilence.Advance(Interval - Tick);
        Assert.Equal(0, childSilence.DeliverDueTimers());
        Assert.Equal(sent, relay.FromChild.Count);

        childSilence.Advance(Tick);
        childSilence.DeliverDueTimers();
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
