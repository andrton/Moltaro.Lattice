namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Probes;

// A root deleted after the checkpoint copied it and before it takes the IDs to remove: the last save
// then carries both the removal of the root and its row. The base must not hold that row once the
// position passed the delete, or a reopen brings the deleted entity back
// (docs/design/checkpoint-and-load.md, "Checkpoint", steps 2 to 4).
//
// The delete is held at the store until the checkpoint has taken its position, and released as it
// starts to copy, on a thread of its own: it then publishes while the checkpoint copies the other
// changed roots, whose images are large enough to keep the copy busy. Whether it lands inside that
// window depends on the scheduler, so the scenario runs several times and each run states the
// guarantee; the failure message says whether the last save carried the removal and the row together.
public sealed class CopiedThenDeletedProbes
{
    private const int Others = 1500;

    [Fact]
    public async Task A_root_deleted_after_its_copy_and_before_the_removals_are_taken_stays_deleted_after_a_later_checkpoint_and_a_reopen()
    {
        var hits = 0;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (await RunAsync())
            {
                hits++;
            }
        }

        // Reported, not asserted: a run that missed the window states the guarantee all the same.
        TestContext.Current.SendDiagnosticMessage($"Runs whose last save removed and saved the same root: {hits} of 12.");
    }

    // True when the last save of the racing checkpoint removed and saved the same root.
    private static async Task<bool> RunAsync()
    {
        var provider = new ControlledProvider();
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool hit;
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, batchRoots: 4 * Others,
            beforeCopy: _ =>
            {
                // The checkpoint of the setup copies too; only the one that starts while the delete is held releases it.
                if (held.Task.IsCompleted)
                {
                    release.Set();
                }

                return Task.CompletedTask;
            }))
        {
            var pieces = master.Set<PieceSchema.Piece>();

            // The piece 1 takes the first slot, so that the checkpoint copies it first.
            await pieces.InsertAsync(PieceSchema.Of(1, 1));
            using (var batch = master.CreateWriteBatch())
            {
                for (var id = 2; id <= Others + 1; id++)
                {
                    batch.Insert(PieceSchema.Of(id, 1));
                }

                await batch.CommitAsync();
            }

            await master.CheckpointAsync();
            using (var batch = master.CreateWriteBatch())
            {
                for (var id = 1; id <= Others + 1; id++)
                {
                    batch.Replace(PieceSchema.Of(id, 1000));
                }

                await batch.CommitAsync();
            }

            provider.Committing = async token =>
            {
                held.TrySetResult();
                // The commit resumes on a thread of its own, at once, and not behind the queue of the pool.
                await Task.Factory.StartNew(() => release.Wait(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            };
            var delete = pieces.DeleteAsync(1L).AsTask();
            await held.Task.WaitAsync(TestWait.Bound);

            await master.CheckpointAsync();
            provider.Committing = null;
            await delete.WaitAsync(TestWait.Bound);

            var last = provider.Saves[^1];
            hit = last.Roots.Any(root => last.Removed.Contains(root.RootId));

            // A later change and a checkpoint whose position passes the delete.
            await pieces.InsertAsync(PieceSchema.Of(Others + 10, 1));
            await master.CheckpointAsync();
            Assert.False(pieces.TryGet(1L, out _));
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.False(reopened.Set<PieceSchema.Piece>().TryGet(1L, out _),
            $"The deleted piece 1 came back; the last save of the racing checkpoint removed and saved it: {hit}.");
        Assert.Equal(Others + 1, reopened.Set<PieceSchema.Piece>().Enumerate().Count());
        return hit;
    }
}
