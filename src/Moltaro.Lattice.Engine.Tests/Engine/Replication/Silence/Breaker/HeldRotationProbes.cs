using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// A store that neither answers nor fails while a write rotates the admission generation, as a silent network does:
// the turn of the store is held through the rotation. Delivery and the load of a child read only the generation
// confirmed last (docs/design/operation-retry-protocol.md), so a new child loads, a following child stays connected,
// and both receive the write once the store answers.
public sealed class HeldRotationProbes
{
    [Fact]
    public async Task A_rotation_held_inside_the_store_neither_delays_the_load_of_a_new_child_nor_ends_a_following_one()
    {
        var provider = new ControlledProvider();
        var operation = new ControlledTime();
        var sending = new ControlledTime();
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = PieceSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = Bound,
            PersistenceRecoveryTimeout = TimeSpan.FromMinutes(5),
        }, new EngineTestInputs { OperationTime = operation, SilenceTime = sending, DisableBackgroundMaintenance = true });
        await ListenFailure.ExplainAsync(master.OpenAsync().AsTask().WaitAsync(Bound));
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        await using var following = await IdleLink.OpenAsync(master, DefaultTimeout);
        await following.Child.WaitForPositionAsync(first.Position, Bound).AsTask().WaitAsync(Bound);

        // The next commit is the rotation the write makes before it takes an ID; the store holds it.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = 1;
        var commits = provider.StateCommits;
        provider.Committing = async token =>
        {
            if (Interlocked.Exchange(ref holding, 0) == 1)
            {
                reached.TrySetResult();
                await answer.Task.WaitAsync(token);
            }
        };
        operation.Advance(WriteCoordinator.GenerationDuration);
        var writing = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask();

        try
        {
            await reached.Task.WaitAsync(Bound);
            Assert.Equal(commits + 1, provider.StateCommits);

            await using var loaded = await IdleLink.OpenAsync(master, DefaultTimeout);

            // The rotation is held for longer than a child waits for a sign of life.
            await IdleLink.ExpectHeartbeatsWhileHeldAsync(sending, [following, loaded]);

            Assert.Equal(first.Position, loaded.Child.Position);
            Assert.Equal(LatticeConnectionStateEnum.Connected, loaded.Child.GetLocalStatus().Connection);
            Assert.Equal(LatticeConnectionStateEnum.Connected, following.Child.GetLocalStatus().Connection);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            Assert.False(writing.IsCompleted);

            answer.TrySetResult();
            var second = await writing.WaitAsync(Bound);
            await loaded.Child.WaitForPositionAsync(second.Position, Bound).AsTask().WaitAsync(Bound);
            await following.Child.WaitForPositionAsync(second.Position, Bound).AsTask().WaitAsync(Bound);
            Assert.True(second.OperationId.Generation > first.OperationId.Generation);
        }
        finally
        {
            answer.TrySetResult();
        }
    }
}
