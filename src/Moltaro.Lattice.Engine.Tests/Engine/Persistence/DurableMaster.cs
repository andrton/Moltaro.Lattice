using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

internal static class DurableMaster
{
    public static async Task<EngineDatabase> OpenAsync(ControlledProvider provider,
        ControlledTime? time = null, Action<LatticeOperationId>? capture = null, TimeSpan? retention = null,
        TimeSpan? attempt = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            Schema = PieceSchema.Schema,
            PersistenceProvider = provider,
            OperationSubmitting = capture,
            OperationRetention = retention ?? TimeSpan.FromMinutes(15),
            PersistenceAttemptTimeout = attempt ?? Bound,
        }, new EngineTestInputs
        {
            OperationTime = time,
            DeliveryTime = time,
            PositionWaitTime = time,
            DisableBackgroundMaintenance = true,
        });

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }

    public static async Task<LatticeException> FailureAsync(Task write, LatticeErrorEnum code, LatticeOperationId id)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
        Assert.Equal(code, failure.Error);
        Assert.Equal(id, failure.OperationId);
        return failure;
    }
}
