using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;

// A delete unlisted while a checkpoint runs, before its second take or while it reads the journal, is removed by
// that checkpoint or by the next, and after a reopen no deleted entity comes back and no live one is lost
// (docs/design/checkpoint-and-load.md, "Checkpoint", steps 2 and 3). Each test fills the page the master opened
// with, so that a delete made while the budget is full is unlisted.
public sealed class UnlistedDeleteDuringCheckpointTests
{
    private const long Page = UnsavedChanges.PageIds;

    [Fact]
    public async Task A_delete_unlisted_between_the_first_and_the_second_take_is_removed_by_that_checkpoint_and_stays_gone()
    {
        var provider = new ControlledProvider();
        var deleted = new List<long>();
        EngineDatabase? node = null;
        var armed = false;
        (ulong Position, long[] RootIds) late = (0, []);
        await using (var master = await OpenAsync(provider, beforeRemovals: async _ =>
        {
            if (!armed)
            {
                return;
            }

            armed = false;
            using (FillTheBudget(node!))
            {
                late = await DeleteAsync(node!, provider, Page + 1, Page + 1);
            }
        }))
        {
            node = master;
            deleted.AddRange(await FillThePageAsync(master, provider));
            armed = true;

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.NotEqual(0UL, late.Position);
            deleted.AddRange(late.RootIds);
            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Null(reopened.Set<PieceSchema.Piece>().Get(Page + 1));
        Assert.Equal(Stored - deleted.Count, StoredKeys(reopened).Length);
    }

    // A delete made while the checkpoint reads the journal comes after its second take.
    [Fact]
    public async Task A_delete_unlisted_while_the_checkpoint_reads_the_journal_sets_UnlistedSince_afresh_and_the_next_checkpoint_removes_it()
    {
        var provider = new ControlledProvider();
        var deleted = new List<long>();
        await using (var master = await OpenAsync(provider))
        {
            deleted.AddRange(await FillThePageAsync(master, provider));
            using (FillTheBudget(master))
            {
                deleted.AddRange((await DeleteAsync(master, provider, Page + 1, Page + 1)).RootIds);
            }

            (ulong Position, long[] RootIds) late = (0, []);
            provider.Reading = async _ =>
            {
                provider.Reading = null;
                using (FillTheBudget(master))
                {
                    late = await DeleteAsync(master, provider, Page + 2, Page + 2);
                }
            };

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Equal(late.Position, master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
            Assert.Equal(1, RowsOf(provider, late.RootIds));
            deleted.AddRange(late.RootIds);

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Stored - deleted.Count, StoredKeys(reopened).Length);
        Assert.Null(reopened.Set<PieceSchema.Piece>().Get(Page + 2));
    }

    // A read of the journal that fails after a delete was unlisted during it: UnlistedSince is the older of the
    // taken position and the new one, and the next checkpoint removes both rows.
    [Fact]
    public async Task A_journal_read_that_fails_after_a_delete_unlisted_during_it_gives_back_the_older_position_and_the_next_checkpoint_removes_both()
    {
        var provider = new ControlledProvider();
        var deleted = new List<long>();
        await using (var master = await OpenAsync(provider))
        {
            deleted.AddRange(await FillThePageAsync(master, provider));
            ulong first;
            using (FillTheBudget(master))
            {
                (first, var rootIds) = await DeleteAsync(master, provider, Page + 1, Page + 1);
                deleted.AddRange(rootIds);
            }

            provider.Reading = async _ =>
            {
                provider.Reading = null;
                using (FillTheBudget(master))
                {
                    deleted.AddRange((await DeleteAsync(master, provider, Page + 2, Page + 2)).RootIds);
                }

                throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the read.");
            };

            await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));

            Assert.Equal(first, master.UnlistedSince);
            Assert.Equal(deleted.Count, RowsOf(provider, deleted));

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Stored - deleted.Count, StoredKeys(reopened).Length);
    }

    // The key of an entity in the base is deleted unlisted and inserted again; the first pass of a checkpoint copies
    // the new entity, which is deleted, unlisted, before the second take. No save of the checkpoint stores it: a
    // store applies the removals and the rows of a save in any order, and its row would otherwise outlive its delete.
    [Fact]
    public async Task A_key_deleted_inserted_again_and_deleted_again_within_one_unlisted_stretch_has_no_row_after_two_checkpoints_and_stays_absent()
    {
        const long again = Page + 1;
        var provider = new ControlledProvider();
        var deleted = new List<long>();
        EngineDatabase? node = null;
        var armed = false;
        await using (var master = await OpenAsync(provider, beforeRemovals: async _ =>
        {
            if (!armed)
            {
                return;
            }

            armed = false;
            using (FillTheBudget(node!))
            {
                deleted.AddRange((await DeleteAsync(node!, provider, again, again)).RootIds);
            }
        }))
        {
            node = master;
            deleted.AddRange(await FillThePageAsync(master, provider));
            using (FillTheBudget(master))
            {
                deleted.AddRange((await DeleteAsync(master, provider, again, again)).RootIds);
            }

            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(again, 20)).AsTask().WaitAsync(Bound);
            armed = true;
            var saves = provider.Saves.Count;

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Equal(Page + 2, deleted.Count);
            foreach (var (removed, roots) in provider.Saves.Skip(saves))
            {
                Assert.DoesNotContain(roots, root => removed.Contains(root.RootId));
                Assert.DoesNotContain(roots, root => deleted.Contains(root.RootId));
            }

            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
            Assert.Equal(Stored - Page - 1, provider.Base.Count);

            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(Stored + 1, 4)).AsTask().WaitAsync(Bound);
            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Equal(0, RowsOf(provider, deleted));
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Null(reopened.Set<PieceSchema.Piece>().Get(again));
        Assert.Equal(Stored - Page - 1, StoredKeys(reopened).Length);
    }
}
