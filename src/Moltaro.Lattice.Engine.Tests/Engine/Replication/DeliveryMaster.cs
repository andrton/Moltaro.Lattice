using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

internal static class DeliveryMaster
{
    // MemoryOnly, or Durable with the store given.
    public static async Task<EngineDatabase> OpenAsync(long? limit = null, long? memory = null,
        TimeSpan? timeout = null, EngineTestInputs? inputs = null, TimeSpan? silence = null, ControlledProvider? store = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = store is null ? LatticePersistenceModeEnum.MemoryOnly : LatticePersistenceModeEnum.Durable,
            PersistenceProvider = store,
            ListenUri = LoopbackAddresses.NextListenUri(),
            MemoryLimit = memory,
            PendingDeliveryByteLimit = limit,
            SlowPeerTimeout = timeout ?? TimeSpan.FromSeconds(30),
            PeerSilenceTimeout = silence,
        }, inputs ?? new EngineTestInputs());

        await ReplicationNodes.OpenListeningAsync(master);
        return master;
    }
}
