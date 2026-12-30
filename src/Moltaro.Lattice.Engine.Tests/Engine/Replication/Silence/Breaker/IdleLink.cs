using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// An idle child behind a relay, whose silence runs on a clock of the test, waiting for its next frame.
internal sealed class IdleLink : IAsyncDisposable
{
    private IdleLink(FrameRelay relay, EngineDatabase child, ControlledTime receiving)
    {
        Relay = relay;
        Child = child;
        Receiving = receiving;
    }

    public FrameRelay Relay { get; }

    public EngineDatabase Child { get; }

    public ControlledTime Receiving { get; }

    public static async Task<IdleLink> OpenAsync(EngineDatabase master, TimeSpan silenceTimeout)
    {
        var receiving = new ControlledTime();
        var relay = FrameRelay.Start(master.ListenUri!);
        try
        {
            var child = await ReplicationNodes.OpenChildAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = relay.Address,
                SynchronizationTimeout = Bound,
                PeerSilenceTimeout = silenceTimeout,
            }, new EngineTestInputs { SilenceTime = receiving });
            await AwaitReceiveAsync(receiving);
            return new IdleLink(relay, child, receiving);
        }
        catch
        {
            await relay.DisposeAsync();
            throw;
        }
    }

    // The frames of the kind given that the relay passed to the child.
    public int Received(FrameKindEnum kind) => Relay.ToChild.Count(frame => frame.Kind == kind);

    // Four intervals of the idle children, each child's clock of silence moving with the master's, so that a child
    // that missed a heartbeat would reach its silence timeout within them. In each the senders wake once, and every
    // child receives one Heartbeat and begins its next wait for a frame; its silence is never due.
    public static async Task ExpectHeartbeatsWhileHeldAsync(ControlledTime sending, IReadOnlyList<IdleLink> links)
    {
        for (var period = 1; period <= 4; period++)
        {
            await Eventually.HoldsAsync(() => sending.ArmedTimers == links.Count, "The connections did not wait idle while the write was held.");
            var arms = links.Select(link => link.Receiving.ArmCount).ToArray();
            var beats = links.Select(link => link.Received(FrameKindEnum.Heartbeat)).ToArray();
            sending.Advance(DefaultInterval);
            foreach (var link in links)
            {
                link.Receiving.Advance(DefaultInterval);
                Assert.Equal(0, link.Receiving.DeliverDueTimers());
            }

            // The senders run inside DeliverDueTimers: one that waits for the lock must not block the test thread.
            var waking = Task.Run(sending.DeliverDueTimers);

            for (var index = 0; index < links.Count; index++)
            {
                await AwaitReceiveAsync(links[index].Receiving, arms[index]);
                Assert.Equal(beats[index] + 1, links[index].Received(FrameKindEnum.Heartbeat));
            }

            Assert.Equal(links.Count, await waking.WaitAsync(Bound));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Child.DisposeAsync().AsTask().WaitAsync(Bound);
        await Relay.DisposeAsync();
    }
}
