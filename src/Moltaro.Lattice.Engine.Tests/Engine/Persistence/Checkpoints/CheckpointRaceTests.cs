using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// Writes that run while a checkpoint copies, and a checkpoint that ends between its saves: the
// base then holds images newer than its position, and a reopen replays the journal after the
// position by the skip rule (docs/design/checkpoint-and-load.md, "Checkpoint").
public sealed class CheckpointRaceTests
{
    [Fact]
    public async Task A_delete_and_a_delete_then_insert_of_the_same_key_between_the_position_and_the_copy_leave_exact_rows()
    {
        var provider = new ControlledProvider();
        EngineDatabase? running = null;
        await using (var master = await CheckpointMaster.OpenAsync(provider, UpdateSchema.Schema, beforeCopy: async token =>
        {
            var items = running!.Set<UpdateItem>();
            await items.DeleteAsync("Ada", token);
            await items.DeleteAsync("Grace", token);
            var again = UpdateSchema.Item("grace");
            again.Login = "Hopper";
            await items.InsertAsync(again, token);
        }))
        {
            var items = master.Set<UpdateItem>();
            foreach (var name in new[] { "Ada", "Grace", "Linus" })
            {
                await items.InsertAsync(UpdateSchema.Item(name));
            }

            running = master;
            var saved = await master.CheckpointAsync();
            Assert.Equal(3UL, saved.Position);
            Assert.Equal(2, provider.Base.Count);
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        var reopenedItems = reopened.Set<UpdateItem>();
        Assert.False(reopenedItems.TryGet("ada", out _));
        Assert.True(reopenedItems.TryGet("GRACE", out var grace));
        Assert.Equal("grace", grace.Id);
        Assert.Equal("Hopper", grace.Login);
        Assert.True(reopenedItems.TryGet("linus", out _));
        Assert.Equal(2, reopenedItems.Enumerate().Count());
    }

    [Fact]
    public async Task A_root_deleted_after_its_copy_and_before_the_removals_are_taken_is_not_saved_with_its_removal_and_stays_deleted()
    {
        var provider = new ControlledProvider();
        EngineDatabase? running = null;
        var deletes = 0;
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, beforeRemovals: async token =>
        {
            if (Interlocked.Increment(ref deletes) == 1)
            {
                await running!.Set<PieceSchema.Piece>().DeleteAsync(1L, token);
            }
        }))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(1, 4));
            await pieces.InsertAsync(PieceSchema.Of(2, 4));
            running = master;

            // The copy took piece 1 before its delete; the one save removes it and stores piece 2 alone.
            Assert.Equal(new CheckpointResult(2, 1, 1, 1), await master.CheckpointAsync());
            Assert.Single(provider.Base);

            // A later checkpoint, whose position passes the delete, forgets the removal.
            await pieces.InsertAsync(PieceSchema.Of(3, 4));
            Assert.Equal(new CheckpointResult(4, 1, 1, 0), await master.CheckpointAsync());
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal([2L, 3L], reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
    }

    [Fact]
    public async Task A_handle_reused_within_one_interval_leaves_no_row_of_the_key_it_held_before()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(1, 4));
            await master.CheckpointAsync();

            await pieces.DeleteAsync(1L);
            master.DrainRetired();
            await pieces.InsertAsync(PieceSchema.Of(2, 4));
            Assert.Equal(1, master.Counters.RootEntries);

            var saved = await master.CheckpointAsync();
            Assert.Equal(1, saved.Roots);
            Assert.Equal(1, saved.Removed);
            Assert.Single(provider.Base);
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(2L, Assert.Single(reopened.Set<PieceSchema.Piece>().Enumerate()).Id);
    }

    [Fact]
    public async Task A_write_batch_that_straddles_the_position_is_applied_whole_with_its_members_in_the_base_skipped()
    {
        var provider = new ControlledProvider();
        EngineDatabase? running = null;
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, batchRoots: 2))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= 4; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, 1));
            }

            await master.CheckpointAsync();
            for (var id = 1; id <= 4; id++)
            {
                await pieces.ReplaceAsync(PieceSchema.Of(id, 2));
            }

            // After the first save of the next checkpoint, which holds the roots of 1 and 2, one batch
            // changes 1, already copied, and 4, not copied yet: the base then holds 4 after the batch
            // and 1 before it.
            running = master;
            provider.Saving = async (saves, token) =>
            {
                if (saves == 2)
                {
                    using var batch = running!.CreateWriteBatch();
                    batch.Replace(PieceSchema.Of(1, 3));
                    batch.Replace(PieceSchema.Of(4, 3));
                    Assert.Equal(9UL, (await batch.CommitAsync(token)).Position.Sequence);
                }
            };

            var saved = await master.CheckpointAsync();
            Assert.Equal(new CheckpointResult(8, 2, 4, 0), saved);
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal((8UL, 9UL), provider.JournalRead);
        var recovery = Assert.NotNull(reopened.Recovery);
        Assert.Equal(1, recovery.Entries);
        Assert.Equal(1, recovery.AppliedChanges);
        Assert.Equal(1, recovery.SkippedChanges);
        var names = reopened.Set<PieceSchema.Piece>().Enumerate().OrderBy(piece => piece.Id).Select(piece => piece.Name.Length);
        Assert.Equal([3, 2, 2, 3], names);
    }

    [Fact]
    public async Task A_checkpoint_that_ends_between_its_saves_reopens_exactly_from_the_old_position()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, batchRoots: 2))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= 5; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, 1));
            }

            await master.CheckpointAsync();
            for (var id = 1; id <= 5; id++)
            {
                await pieces.ReplaceAsync(PieceSchema.Of(id, 2));
            }

            await pieces.InsertAsync(PieceSchema.Of(6, 2));

            // The first save of the second checkpoint reaches the store, the second never does.
            provider.Saving = (saves, _) => saves == 4
                ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store went away.")
                : Task.CompletedTask;
            var failure = await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync());
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.Equal([5UL], provider.Moves);
            Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
            provider.Saving = null;

            await pieces.ReplaceAsync(PieceSchema.Of(1, 3));
            await pieces.DeleteAsync(2L);
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal((5UL, 13UL), provider.JournalRead);
        var recovery = Assert.NotNull(reopened.Recovery);
        Assert.Equal(8, recovery.Entries);
        Assert.Equal(2, recovery.SkippedChanges);
        Assert.Equal(13UL, reopened.Position.Sequence);
        var names = reopened.Set<PieceSchema.Piece>().Enumerate().OrderBy(piece => piece.Id)
            .Select(piece => (piece.Id, piece.Name.Length));
        Assert.Equal([(1L, 3), (3L, 2), (4L, 2), (5L, 2), (6L, 2)], names);
    }

    [Fact]
    public async Task A_sparse_update_of_a_root_missing_from_the_base_and_of_a_newer_image_replays_exactly()
    {
        var provider = new ControlledProvider();
        EngineDatabase? running = null;
        await using (var master = await CheckpointMaster.OpenAsync(provider, UpdateSchema.Schema, beforeCopy: async token =>
        {
            var update = running!.Set<UpdateItem>().CreateUpdate("Grace");
            update.Assign("Login", "Hopper");
            await update.CommitAsync(token);
        }))
        {
            var items = master.Set<UpdateItem>();
            await items.InsertAsync(UpdateSchema.Item("Ada"));
            await items.InsertAsync(UpdateSchema.Item("Grace"));
            running = master;

            // Grace changes after the checkpoint took position 2 and is copied as she is after it.
            Assert.Equal(2UL, (await master.CheckpointAsync()).Position);

            var grace = items.CreateUpdate("grace");
            grace.ListAppend("Scores", 30);
            await grace.CommitAsync();
            await items.InsertAsync(UpdateSchema.Item("Alan"));
            var alan = items.CreateUpdate("alan");
            alan.Assign("Home.City", "Łódź");
            await alan.CommitAsync();
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal((2UL, 6UL), provider.JournalRead);
        var recovery = Assert.NotNull(reopened.Recovery);
        Assert.Equal(4, recovery.Entries);
        Assert.Equal(1, recovery.SkippedChanges);
        Assert.Equal(3, recovery.AppliedChanges);
        var items2 = reopened.Set<UpdateItem>();
        Assert.True(items2.TryGet("grace", out var hopper));
        Assert.Equal("Hopper", hopper.Login);
        Assert.Equal([10, 20, 30], hopper.Scores);
        Assert.True(items2.TryGet("alan", out var alanItem));
        Assert.Equal("Łódź", alanItem.Home!.City);
        Assert.Equal("Alan", Assert.Single(items2.Index("ByCity").Find(IndexKey.Equal("Łódź"))).Id);
    }
}
