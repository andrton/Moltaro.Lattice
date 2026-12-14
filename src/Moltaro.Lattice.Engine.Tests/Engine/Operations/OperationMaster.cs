using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Operations;

internal static class OperationMaster
{
    public static async Task<EngineDatabase> OpenAsync(ControlledTime time, Action<LatticeOperationId>? capture = null,
        HeldPersistence? storage = null, TimeSpan? retention = null, TimeSpan? timeout = null, CountingNativeAllocator? allocator = null)
    {
        var node = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MemoryLimit = 3L * InstanceBudget.Segment,
            OperationSubmitting = capture,
            OperationRetention = retention ?? TimeSpan.FromMinutes(15),
            OperationAdmissionTimeout = timeout ?? TimeSpan.FromMinutes(20),
        }, new EngineTestInputs
        {
            Allocator = allocator,
            OperationTime = time,
            Persistence = storage,
            DisableBackgroundMaintenance = true,
        });

        await node.OpenAsync().AsTask().WaitAsync(Bound);
        return node;
    }

    public static async Task ExpectExpiredAsync(EngineDatabase node, LatticeOperationId id, long key)
    {
        Assert.Equal(LatticeOperationStateEnum.Expired, (await node.GetOperationStatusAsync(id)).State);
        var position = node.Position;
        var failure = await Assert.ThrowsAsync<LatticeException>(() =>
            node.Set("Piece").DeleteAsync(key, LatticeSession.ForRetry(id)).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationExpired, failure.Error);
        Assert.Equal(position, node.Position);
    }
}
