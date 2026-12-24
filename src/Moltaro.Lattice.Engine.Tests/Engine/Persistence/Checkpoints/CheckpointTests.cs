using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Persistence;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Persistence;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// What a checkpoint saves and what a reopen loads from it: the base holds one row per live root
// at the position, and a reopen replays only the journal after the position
// (docs/design/checkpoint-and-load.md).
public sealed class CheckpointTests
{
    [Fact]
    public async Task A_reopened_master_loads_the_saved_base_and_replays_only_the_journal_after_its_position()
    {
        var provider = new ControlledProvider();
        LatticeRevision ada;
        LatticeRevision grace;
        LatticeRevision alan;
        LatticePosition last;
        await using (var master = await CheckpointMaster.OpenAsync(provider, UpdateSchema.Schema))
        {
            var items = master.Set<UpdateItem>();
            await items.InsertAsync(UpdateSchema.Item("Ada"));
            await items.InsertAsync(UpdateSchema.Item("Grace"));
            await items.InsertAsync(UpdateSchema.Item("Linus"));

            var saved = await master.CheckpointAsync();
            Assert.Equal(new CheckpointResult(3, 1, 3, 0), saved);
            Assert.Equal([3UL], provider.Moves);
            Assert.Equal(3, provider.Base.Count);

            var renamed = UpdateSchema.Item("Ada");
            renamed.Login = "Lovelace";
            await items.ReplaceAsync(renamed);
            await items.DeleteAsync("linus");
            await items.InsertAsync(UpdateSchema.Item("Alan"));
            Assert.True(items.TryGet("ada", out _, out ada));
            Assert.True(items.TryGet("grace", out _, out grace));
            Assert.True(items.TryGet("alan", out _, out alan));
            last = master.Position;
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(3, provider.BaseImagesRead);
        Assert.Equal((3UL, 6UL), provider.JournalRead);
        Assert.Equal(3, provider.JournalEntriesRead);
        var recovery = Assert.NotNull(reopened.Recovery);
        Assert.Equal(3, recovery.BaseRoots);
        Assert.True(recovery.BaseBytes > 0);
        Assert.Equal(3, recovery.Entries);
        Assert.Equal(3, recovery.AppliedChanges);
        Assert.Equal(0, recovery.SkippedChanges);

        Assert.Equal(last, reopened.Position);
        var reopenedItems = reopened.Set<UpdateItem>();
        Assert.True(reopenedItems.TryGet("ADA", out var item, out var revision));
        Assert.Equal(ada, revision);
        Assert.Equal("Lovelace", item.Login);
        Assert.True(reopenedItems.TryGet("Grace", out _, out revision));
        Assert.Equal(grace, revision);
        Assert.True(reopenedItems.TryGet("Alan", out _, out revision));
        Assert.Equal(alan, revision);
        Assert.False(reopenedItems.TryGet("Linus", out _));
        Assert.Equal("Ada", Assert.Single(reopenedItems.Index("ByLogin").Find(IndexKey.Equal("lovelace"))).Id);
        Assert.Equal(3, reopenedItems.Index("ByCity").Find(IndexKey.Equal("Oslo")).Count());
    }

    [Fact]
    public async Task A_checkpoint_saves_only_the_roots_changed_since_the_last_one_and_removes_the_rows_of_deleted_roots()
    {
        var provider = new ControlledProvider();
        await using var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema);
        var pieces = master.Set<PieceSchema.Piece>();
        for (var id = 1; id <= 3; id++)
        {
            await pieces.InsertAsync(PieceSchema.Of(id, 4));
        }

        Assert.Equal(new CheckpointResult(3, 1, 3, 0), await master.CheckpointAsync());

        await pieces.ReplaceAsync(PieceSchema.Of(2, 8));
        await pieces.DeleteAsync(3L);
        Assert.Equal(new CheckpointResult(5, 1, 1, 1), await master.CheckpointAsync());
        var (removed, roots) = provider.Saves[^1];
        Assert.Single(removed);
        Assert.Single(roots);
        Assert.Equal(2, provider.Base.Count);
        Assert.Equal([3UL, 5UL], provider.Moves);

        // Nothing changed and the position stayed: nothing is saved and nothing moves.
        Assert.Equal(new CheckpointResult(5, 0, 0, 0), await master.CheckpointAsync());
        Assert.Equal(2, provider.Saves.Count);
        Assert.Equal([3UL, 5UL], provider.Moves);

        // A delete of an absent key changes no root but moves the position.
        await pieces.DeleteAsync(42L);
        Assert.Equal(new CheckpointResult(6, 0, 0, 0), await master.CheckpointAsync());
        Assert.Equal(2, provider.Saves.Count);
        Assert.Equal([3UL, 5UL, 6UL], provider.Moves);
    }

    [Fact]
    public async Task A_database_without_a_write_saves_nothing_and_an_emptied_one_reopens_empty_at_its_position()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            Assert.Equal(new CheckpointResult(0, 0, 0, 0), await master.CheckpointAsync());
            Assert.Empty(provider.Saves);
            Assert.Empty(provider.Moves);

            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(1, 4));
            await pieces.DeleteAsync(1L);
            var saved = await master.CheckpointAsync();
            Assert.Equal(2UL, saved.Position);
            Assert.Equal(0, saved.Roots);
            Assert.Empty(provider.Base);
            Assert.Equal([2UL], provider.Moves);
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(0, provider.BaseImagesRead);
        Assert.Equal((2UL, 2UL), provider.JournalRead);
        Assert.Equal(0, provider.JournalEntriesRead);
        Assert.Equal(2UL, reopened.Position.Sequence);
        Assert.Empty(reopened.Set<PieceSchema.Piece>().Enumerate());
    }

    [Fact]
    public async Task One_root_is_one_row_that_reopens_with_its_revision_and_without_a_journal_entry()
    {
        var provider = new ControlledProvider();
        LatticeRevision revision;
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(7, 3, note: 5, data: 70_000));
            Assert.True(pieces.TryGet(7L, out _, out revision));
            Assert.Equal(new CheckpointResult(1, 1, 1, 0), await master.CheckpointAsync());
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(1, provider.BaseImagesRead);
        Assert.Equal(0, provider.JournalEntriesRead);
        Assert.True(reopened.Set<PieceSchema.Piece>().TryGet(7L, out var piece, out var reopenedRevision));
        Assert.Equal(revision, reopenedRevision);
        Assert.Equal("ooooo", piece.Note);
        Assert.Equal(70_000, piece.Data!.Length);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(5, 2)]
    public async Task Exactly_one_batch_of_roots_is_one_save_and_one_root_more_takes_a_second(int roots, int saves)
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, batchRoots: 4))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= roots; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, id));
            }

            Assert.Equal(new CheckpointResult((ulong)roots, saves, roots, 0), await master.CheckpointAsync());
            Assert.Equal(saves, provider.Saves.Count);
            Assert.All(provider.Saves, save => Assert.InRange(save.Roots.Length, 1, 4));
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(roots, provider.BaseImagesRead);
        Assert.Equal(Enumerable.Range(1, roots).Select(id => (long)id),
            reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
    }

    // A save sends the key of a root beside its row, however long it is (docs/design/checkpoint-and-load.md, Checkpoint, 3).
    [Fact(Skip = "A save of the base does not count the long keys of its roots yet.")]
    public async Task The_keys_of_the_roots_count_in_the_size_of_a_save()
    {
        const int Entities = 40;
        const int KeyBytes = 200 * 1024;
        const int SaveBytes = 4 * 1024 * 1024;
        var provider = new ControlledProvider();
        await using var master = await CheckpointMaster.OpenAsync(provider, UpdateSchema.Schema);
        var items = master.Set<UpdateItem>();
        for (var id = 0; id < Entities; id++)
        {
            await items.InsertAsync(UpdateSchema.Item($"{id:D2}".PadRight(KeyBytes, 'n')));
        }

        await master.CheckpointAsync();

        Assert.Equal(Entities, provider.Saves.Sum(save => save.Roots.Length));
        Assert.All(provider.Saves, save =>
        {
            // The root that fills a save goes with it.
            var before = save.Roots.SkipLast(1).Sum(root => root.Key.Length + root.Image.Length);
            Assert.InRange(before, 0, SaveBytes);
        });
    }

    [Fact]
    public async Task Null_index_values_and_dictionary_texts_survive_the_base_and_the_build_of_the_indexes()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, UpdateSchema.Schema))
        {
            var items = master.Set<UpdateItem>();
            var homeless = UpdateSchema.Item("Ada");
            homeless.Home = null;
            homeless.Label = "first label";
            await items.InsertAsync(homeless);
            var other = UpdateSchema.Item("Grace");
            other.Home = null;
            await items.InsertAsync(other);
            await items.InsertAsync(UpdateSchema.Item("Alan"));
            await master.CheckpointAsync();
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        var reopenedItems = reopened.Set<UpdateItem>();
        Assert.Equal(["Ada", "Grace"],
            reopenedItems.Index("ByCity").Find(IndexKey.Equal((string?)null)).Select(item => item.Id).Order());
        Assert.Equal("Alan", Assert.Single(reopenedItems.Index("ByCity").Find(IndexKey.Equal("Oslo"))).Id);
        Assert.True(reopenedItems.TryGet("ada", out var ada));
        Assert.Equal("first label", ada.Label);
        Assert.True(reopenedItems.TryGet("alan", out var alan));
        Assert.Equal("shared label", alan.Label);
        Assert.Equal(2, reopened.Counters.TextEntries);
    }

    [Fact]
    public async Task Two_spellings_the_key_comparison_holds_equal_share_one_row()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, UpdateSchema.Schema))
        {
            var items = master.Set<UpdateItem>();
            await items.InsertAsync(UpdateSchema.Item("Ada"));
            await master.CheckpointAsync();
            Assert.Single(provider.Base);

            await items.DeleteAsync("ada");
            await items.InsertAsync(UpdateSchema.Item("ADA"));
            var saved = await master.CheckpointAsync();
            Assert.Equal(1, saved.Roots);
            Assert.Equal(1, saved.Removed);
            Assert.Single(provider.Base);
        }

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        var item = Assert.Single(reopened.Set<UpdateItem>().Enumerate());
        Assert.Equal("ADA", item.Id);
    }

    [Fact]
    public async Task A_delete_replayed_at_reopen_removes_its_row_at_the_next_checkpoint()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(1, 4));
            await pieces.InsertAsync(PieceSchema.Of(2, 4));
            await master.CheckpointAsync();
            await pieces.DeleteAsync(1L);
        }

        await using (var reopened = await CheckpointMaster.ReopenAsync(provider))
        {
            Assert.Equal(2, provider.Base.Count);
            var saved = await reopened.CheckpointAsync();
            Assert.Equal(new CheckpointResult(3, 1, 0, 1), saved);
            Assert.Single(provider.Base);
        }

        await using var again = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(1, provider.BaseImagesRead);
        Assert.Equal(0, provider.JournalEntriesRead);
        Assert.Equal(2L, Assert.Single(again.Set<PieceSchema.Piece>().Enumerate()).Id);
    }

    [Fact]
    public async Task A_checkpoint_after_a_reopen_saves_the_roots_the_replayed_journal_changed()
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(1, 4));
            await pieces.InsertAsync(PieceSchema.Of(2, 4));
            await master.CheckpointAsync();
            await pieces.ReplaceAsync(PieceSchema.Of(2, 9));
            await pieces.InsertAsync(PieceSchema.Of(3, 4));
        }

        await using (var reopened = await CheckpointMaster.ReopenAsync(provider))
        {
            Assert.Equal(new CheckpointResult(4, 1, 2, 0), await reopened.CheckpointAsync());
        }

        await using var again = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(3, provider.BaseImagesRead);
        Assert.Equal((4UL, 4UL), provider.JournalRead);
        Assert.True(again.Set<PieceSchema.Piece>().TryGet(2L, out var piece));
        Assert.Equal(9, piece.Name.Length);
    }
}
