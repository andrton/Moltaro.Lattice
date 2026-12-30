using Moltaro.Lattice.TestNode;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.PostgreSql.Tests.Processes;

// A child process that the system stops keeps its connection and says nothing more, on the clocks of the machine.
public sealed class FrozenChildTests
{
    // Long enough for the signs of life of a child on a busy machine, a third of it apart.
    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(5);

    // The patience of the waiting child. Below SlowPeerTimeout, so that no other deadline hands the lock on within it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task A_child_process_that_the_system_stops_loses_its_lock_to_a_waiting_child_and_learns_of_it_when_it_goes_on()
    {
        Assert.SkipUnless(ProcessPause.Exists, ProcessPause.Missing);
        await using var master = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = DurableSchema.Compile(),
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = LoopbackAddresses.NextListenUri(),
            PeerSilenceTimeout = SilenceTimeout,
        });
        await using var frozen = new Node("lock-watcher", store: master.ListenUri!.ToString());
        try
        {
            Assert.True(await frozen.ReadAsync<bool>());

            // Opened only now: a child of this process need not give signs of life while the other process starts.
            await using var other = await LatticeDatabase.OpenAsync(new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                MasterUri = master.ListenUri,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            });
            Assert.Null(await other.Locks.TryAcquireExclusiveAsync(NodeLock.Name));

            frozen.Freeze();
            await using var next = await other.Locks.AcquireExclusiveAsync(NodeLock.Name, Patience);
            frozen.GoOn();

            Assert.True(await frozen.ReadAsync<bool>(), "The loss token of the stopped child was not set.");
            Assert.True(await frozen.ReadAsync<bool>(), "The stopped child came back with the lock that has passed on.");
            Assert.False(next.LockLostToken.IsCancellationRequested);
            Assert.Equal(LatticeConnectionStateEnum.Connected, other.GetLocalStatus().Connection);
        }
        finally
        {
            await frozen.KillAsync();
        }
    }
}
