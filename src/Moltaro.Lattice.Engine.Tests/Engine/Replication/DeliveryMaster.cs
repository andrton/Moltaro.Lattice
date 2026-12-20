using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication;

internal static class DeliveryMaster
{
    public static async Task<EngineDatabase> OpenAsync(long? limit = null, long? memory = null,
        TimeSpan? timeout = null, EngineTestInputs? inputs = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = MasterAndChild.Loopback,
            MemoryLimit = memory,
            PendingDeliveryByteLimit = limit,
            SlowPeerTimeout = timeout ?? TimeSpan.FromSeconds(30),
        }, inputs ?? new EngineTestInputs());

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }
}
