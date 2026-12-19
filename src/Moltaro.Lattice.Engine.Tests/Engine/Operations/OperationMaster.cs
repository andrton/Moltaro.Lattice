using Moltaro.Lattice.Access;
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
            DatabaseName = TestOptions.DatabaseName,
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

    // Deletes the absent key 1 until a delete waits for a place for its result, and returns that delete. Nothing
    // else writes on the master, so every absent delete completes at once until the last charged place for a
    // retained result is taken.
    public static async Task<Task<LatticeWriteResult>> FillUntilWaitingAsync(ILatticeSet<PieceSchema.Piece> items, CancellationToken token)
    {
        for (var call = 0; call < 4096; call++)
        {
            var attempt = items.DeleteAsync(1L, token);
            if (!attempt.IsCompleted)
            {
                return attempt.AsTask();
            }

            Assert.False((await attempt).Changed);
        }

        throw new InvalidOperationException("The repeatable absent deletes never reached the full receipt budget.");
    }

    public static async Task ExpectExpiredAsync(EngineDatabase node, LatticeOperationId id, long key)
    {
        Assert.Equal(LatticeOperationStateEnum.Expired, (await node.GetOperationStatusAsync(id)).State);
        var position = node.Position;
        var failure = await Assert.ThrowsAsync<LatticeException>(() =>
            node.Set("Piece").DeleteAsync(key, id).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.OperationExpired, failure.Error);
        Assert.Equal(position, node.Position);
    }
}
