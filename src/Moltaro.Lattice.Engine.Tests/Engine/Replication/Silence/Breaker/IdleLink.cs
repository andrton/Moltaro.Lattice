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

    public static async Task<IdleLink> OpenAsync(EngineDatabase master, TimeSpan masterSilenceTimeout)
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
                MasterSilenceTimeout = masterSilenceTimeout,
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

    public async ValueTask DisposeAsync()
    {
        await Child.DisposeAsync();
        await Relay.DisposeAsync();
    }
}
