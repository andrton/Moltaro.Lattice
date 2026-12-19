using Moltaro.Lattice.Schema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// A Durable master whose checkpoints only the test starts (EngineDatabase.CheckpointAsync):
// the background workers are off, so no checkpoint runs on its own.
internal static class CheckpointMaster
{
    public static async Task<EngineDatabase> OpenAsync(ControlledProvider provider, LatticeSchema? schema,
        int? batchRoots = null, Func<CancellationToken, Task>? beforeCopy = null,
        Func<CancellationToken, Task>? beforeRemovals = null)
    {
        var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = schema,
            OpenTimeout = Bound,

            // A call of the provider that a test holds ends when the test releases it, not at the attempt timeout.
            PersistenceAttemptTimeout = Bound,
        }, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            CheckpointBatchRoots = batchRoots,
            BeforeCheckpointCopy = beforeCopy,
            BeforeCheckpointRemovals = beforeRemovals,
        });

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        return master;
    }

    // The store opened again without a schema, as a restart opens it.
    public static Task<EngineDatabase> ReopenAsync(ControlledProvider provider, int? batchRoots = null) =>
        OpenAsync(provider, null, batchRoots);
}
