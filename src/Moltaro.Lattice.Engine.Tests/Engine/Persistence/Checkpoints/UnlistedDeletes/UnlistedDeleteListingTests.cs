using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;

// A Durable master lists the stored root ID of a delete while its pages have room or the budget gives a page;
// a delete it cannot list sets UnlistedSince to its position when it is null, and the next checkpoint reads the
// journal from there and removes the rows of those deletes as of the listed ones (docs/design/checkpoint-and-load.md,
// "Checkpoint"). Each test fills the page the master opened with, then fills the budget so that no second page fits.
public sealed class UnlistedDeleteListingTests
{
    private const long Page = UnsavedChanges.PageIds;

    [Fact]
    public async Task The_1024th_delete_since_the_base_fills_the_page_the_1025th_is_unlisted_a_checkpoint_removes_the_rows_of_both_and_the_next_delete_is_listed()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var (_, listed) = await DeleteAsync(master, provider, 1, Page - 1);
        (ulong Position, long[] RootIds) last;
        (ulong Position, long[] RootIds) unlisted;
        using (FillTheBudget(master))
        {
            last = await DeleteAsync(master, provider, Page, Page);
            Assert.Null(master.UnlistedSince);
            Assert.Equal(1, UnsavedPages(master));

            unlisted = await DeleteAsync(master, provider, Page + 1, Page + 1);
            Assert.Equal(unlisted.Position, master.UnlistedSince);
            Assert.Equal(1, UnsavedPages(master));
        }

        Assert.Equal(2, RowsOf(provider, [.. last.RootIds, .. unlisted.RootIds]));
        var reads = provider.JournalReads.Count;

        var saved = await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal((unlisted.Position - 1, saved.Position), Assert.Single(provider.JournalReads.Skip(reads)));
        Assert.Equal(0, RowsOf(provider, [.. listed, .. last.RootIds, .. unlisted.RootIds]));
        Assert.Equal(Stored - Page - 1, provider.Base.Count);
        Assert.Null(master.UnlistedSince);

        await DeleteAsync(master, provider, Page + 2, Page + 2);
        Assert.Null(master.UnlistedSince);
    }

    [Fact]
    public async Task Unlisted_then_listed_then_unlisted_deletes_keep_the_position_of_the_first_until_a_checkpoint_takes_it_and_it_removes_every_row()
    {
        var provider = new ControlledProvider();
        await using var master = await OpenAsync(provider);
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        ulong first;
        using (FillTheBudget(master))
        {
            (first, var rootIds) = await DeleteAsync(master, provider, Page + 1, Page + 1);
            deleted.AddRange(rootIds);
            deleted.AddRange((await DeleteAsync(master, provider, Page + 2, Page + 2)).RootIds);
            Assert.Equal(first, master.UnlistedSince);
        }

        // With the budget free a page can be had: these deletes are listed, and the second page is full.
        deleted.AddRange((await DeleteAsync(master, provider, Page + 3, Page + 3)).RootIds);
        Assert.Equal(2, UnsavedPages(master));
        deleted.AddRange((await DeleteAsync(master, provider, Page + 4, (2 * Page) + 2)).RootIds);
        Assert.Equal(2, UnsavedPages(master));
        Assert.Equal(first, master.UnlistedSince);

        using (FillTheBudget(master))
        {
            deleted.AddRange((await DeleteAsync(master, provider, (2 * Page) + 3, (2 * Page) + 3)).RootIds);
        }

        Assert.Equal(first, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal(0, RowsOf(provider, deleted));
        Assert.Equal(Stored - deleted.Count, provider.Base.Count);
        Assert.Null(master.UnlistedSince);
    }

    // The first deletes of the batch fill the page, the others are unlisted from the position of the batch.
    [Fact]
    public async Task A_write_batch_whose_deletes_go_past_a_full_page_lists_some_and_leaves_the_rest_unlisted_and_one_checkpoint_removes_every_row()
    {
        var provider = new ControlledProvider();
        var deleted = new List<long>();
        await using (var master = await OpenAsync(provider))
        {
            deleted.AddRange((await DeleteAsync(master, provider, 1, Page - 8)).RootIds);

            // The batch is built first: its builder charges its members.
            using var batch = master.CreateWriteBatch();
            for (var key = Page - 7; key <= Page + 8; key++)
            {
                batch.Delete("Piece", key);
            }

            ulong position;
            using (FillTheBudget(master))
            {
                var committed = await batch.CommitAsync().AsTask().WaitAsync(Bound);
                Assert.True(committed.Changed);
                position = committed.Position.Sequence;
            }

            var rootIds = RootIdsAt(provider, position);
            Assert.Equal(16, rootIds.Length);
            deleted.AddRange(rootIds);
            Assert.Equal(position, master.UnlistedSince);

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
            Assert.Equal(Stored - deleted.Count, provider.Base.Count);
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Stored - deleted.Count, StoredKeys(reopened).Length);
    }
}
