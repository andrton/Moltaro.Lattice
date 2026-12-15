using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

internal static class DurableMaster
{
    public static async Task<EngineDatabase> OpenAsync(ControlledProvider provider,
        ControlledTime? time = null, Action<LatticeOperationId>? capture = null, TimeSpan? retention = null,
        TimeSpan? attempt = null, ControlledTime? leadership = null, TimeSpan? recovery = null, TimeSpan? interval = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            Schema = PieceSchema.Schema,
            PersistenceProvider = provider,
            OperationSubmitting = capture,
            OperationRetention = retention ?? TimeSpan.FromMinutes(15),
            PersistenceAttemptTimeout = attempt ?? Bound,
            PersistenceRecoveryTimeout = recovery ?? TimeSpan.FromSeconds(30),
            LeadershipCheckInterval = interval ?? TimeSpan.FromSeconds(5),
        }, new EngineTestInputs
        {
            OperationTime = time,
            DeliveryTime = time,
            PositionWaitTime = time,
            LeadershipTime = leadership,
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

    // Moves the clock of the leadership one step at a time, each once the master has armed a timer on it
    // beyond the count given, until the task ends; returns the time moved. The step covers every pause
    // between two attempts. The caller takes the count before the failure that starts the attempts.
    public static async Task<TimeSpan> DriveAsync(ControlledTime leadership, int arms, Task until, TimeSpan step)
    {
        var moved = TimeSpan.Zero;
        while (true)
        {
            await Replication.Eventually.HoldsAsync(() => until.IsCompleted || leadership.ArmCount > arms,
                "The master armed no timer for its next attempt.");
            if (until.IsCompleted)
            {
                return moved;
            }

            arms = leadership.ArmCount;
            leadership.Advance(step);
            moved += step;
            leadership.DeliverDueTimers();
        }
    }
}
