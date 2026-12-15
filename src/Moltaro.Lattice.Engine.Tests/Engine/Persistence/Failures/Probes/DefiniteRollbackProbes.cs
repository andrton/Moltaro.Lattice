using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.Probes;

// Probes of a definite rollback against docs/design/milestone-1-engine-contract.md, "How a failure of the
// store ends": the group publishes nothing and gives back what it held, so a write of the same entity that
// waited behind it runs on the state without it, in memory as in the store, and the master stays Ready.
public sealed class DefiniteRollbackProbes
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_that_waited_behind_a_group_rolled_back_runs_on_the_state_without_that_group(bool upsert)
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));

        var dependentQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Committing = async _ =>
        {
            provider.Committing = null;
            await dependentQueued.Task;
            throw new LatticeException(LatticeErrorEnum.Unavailable, "Rolled back.");
        };

        var insert = pieces.InsertAsync(PieceSchema.Of(2, 5)).AsTask();
        var dependent = upsert
            ? pieces.UpsertAsync(PieceSchema.Of(2, 7)).AsTask()
            : pieces.ReplaceAsync(PieceSchema.Of(2, 7)).AsTask();
        await Replication.Eventually.HoldsAsync(() => master.GetLocalStatus().QueuedWrites == 2,
            "The write of the same entity did not wait behind the group.");
        dependentQueued.SetResult();

        Assert.Equal(LatticeErrorEnum.Unavailable, (await Assert.ThrowsAsync<LatticeException>(() => insert)).Error);
        if (upsert)
        {
            Assert.Equal(2UL, (await dependent).Position.Sequence);
            Assert.Equal(7, pieces.Get(2L)!.Name.Length);
        }
        else
        {
            await Assert.ThrowsAsync<LatticeException>(() => dependent);
            Assert.Null(pieces.Get(2L));
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        Assert.Equal(upsert ? 2 : 1, provider.Journal.Count);
        Assert.Equal(3UL - (upsert ? 0UL : 1UL), (await pieces.InsertAsync(PieceSchema.Of(3, 3))).Position.Sequence);
    }
}
