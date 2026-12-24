using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes.UnlistedDeleteMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.UnlistedDeletes;

// The second take of a checkpoint takes UnlistedSince and clears it; a checkpoint that fails before its last save
// committed gives it back, one whose last save committed gives back nothing (docs/design/checkpoint-and-load.md,
// "Checkpoint"). The test provider refuses a read of the journal from below the base position, as a store that
// discarded it. Each test fills the page the master opened with, so that a delete made while the budget is full is
// unlisted, also between the second take and the move, while the taken IDs are still listed.
public sealed class UnlistedDeleteCheckpointTests
{
    private const long Page = UnsavedChanges.PageIds;

    [Fact]
    public async Task A_delete_unlisted_between_the_second_take_and_the_move_sets_UnlistedSince_to_its_position_and_a_second_checkpoint_removes_its_row_for_good()
    {
        var provider = new ControlledProvider();
        (ulong Position, long[] RootIds) late = (0, []);
        await using (var master = await OpenAsync(provider))
        {
            var listed = await FillThePageAsync(master, provider);
            provider.Moving = async _ =>
            {
                provider.Moving = null;
                using (FillTheBudget(master))
                {
                    late = await DeleteAsync(master, provider, Page + 1, Page + 1);
                }
            };

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Equal(late.Position, master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, listed));
            Assert.Equal(1, RowsOf(provider, late.RootIds));

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, late.RootIds));
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Null(reopened.Set<PieceSchema.Piece>().Get(Page + 1));
        Assert.Equal(Stored - Page - 1, StoredKeys(reopened).Length);
    }

    [Theory]
    [InlineData("journal read")]
    [InlineData("save")]
    [InlineData("memory")]
    public async Task A_checkpoint_that_fails_while_UnlistedSince_is_set_leaves_it_as_before_and_the_next_checkpoint_removes_every_row(string failure)
    {
        var provider = new ControlledProvider();
        EngineDatabase? node = null;
        IDisposable? full = null;
        var failing = false;
        await using var master = await OpenAsync(provider, beforeRemovals: cancellationToken =>
        {
            // Refused for memory: the budget is full from the second take of the checkpoint on.
            if (failing && failure == "memory")
            {
                full = LeaveAbout(node!, 0, out _);
            }

            return Task.CompletedTask;
        });
        node = master;
        var deleted = new List<long>(await FillThePageAsync(master, provider));
        ulong since;
        using (FillTheBudget(master))
        {
            var unlisted = await DeleteAsync(master, provider, Page + 1, Page + 1);
            since = unlisted.Position;
            deleted.AddRange(unlisted.RootIds);
        }

        Assert.Equal(since, master.UnlistedSince);
        provider.Reading = _ => failure == "journal read"
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the read.")
            : Task.CompletedTask;
        provider.Saving = (_, _) => failure == "save"
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the save.")
            : Task.CompletedTask;
        failing = true;

        var error = await Assert.ThrowsAnyAsync<Exception>(() => master.CheckpointAsync().WaitAsync(Bound));

        full?.Dispose();
        failing = false;
        provider.Reading = null;
        provider.Saving = null;
        Assert.IsType(failure == "memory" ? typeof(BudgetRefusedException) : typeof(LatticeException), error);
        Assert.Equal(since, master.UnlistedSince);
        Assert.Equal(deleted.Count, RowsOf(provider, deleted));

        await master.CheckpointAsync().WaitAsync(Bound);

        Assert.Equal(0, RowsOf(provider, deleted));
        Assert.Equal(Stored - deleted.Count, provider.Base.Count);
        Assert.Null(master.UnlistedSince);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_move_that_commits_and_loses_its_reply_leaves_UnlistedSince_null_or_at_a_delete_unlisted_after_the_take_and_the_next_checkpoint_succeeds(bool deleteAfterTheTake)
    {
        var provider = new ControlledProvider();
        var deleted = new List<long>();
        await using (var master = await OpenAsync(provider))
        {
            deleted.AddRange(await FillThePageAsync(master, provider));
            (ulong Position, long[] RootIds) taken;
            using (FillTheBudget(master))
            {
                taken = await DeleteAsync(master, provider, Page + 1, Page + 1);
                deleted.AddRange(taken.RootIds);
            }

            Assert.Equal(taken.Position, master.UnlistedSince);
            ulong? late = null;
            provider.Moving = async _ =>
            {
                provider.Moving = null;
                if (deleteAfterTheTake)
                {
                    using (FillTheBudget(master))
                    {
                        var unlisted = await DeleteAsync(master, provider, Page + 2, Page + 2);
                        late = unlisted.Position;
                        deleted.AddRange(unlisted.RootIds);
                    }
                }
            };
            provider.Moved = () =>
            {
                provider.Moved = null;
                throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The reply of the move was lost.");
            };

            await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));

            Assert.Equal(taken.Position, provider.Head.BaseSequence);
            Assert.Equal(late, master.UnlistedSince);

            await master.CheckpointAsync().WaitAsync(Bound);

            Assert.Equal(0, RowsOf(provider, deleted));
            Assert.Null(master.UnlistedSince);
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Stored - deleted.Count, StoredKeys(reopened).Length);
        Assert.Null(reopened.Set<PieceSchema.Piece>().Get(Page + 1));
    }

    // The checkpoint forgot the deletes it had read from the journal once its last save was confirmed, and the store then
    // failed over to a standby that lacks its saves. The next checkpoint would move the base past the deletes.
    [Fact]
    public async Task A_failover_that_lost_the_saves_of_a_checkpoint_lets_no_later_one_move_the_base_and_a_reopen_holds_no_deleted_entity()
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

            var standby = provider.Copy();
            provider.Moving = _ =>
            {
                provider.Moving = null;
                provider.FailOverTo(standby);
                throw new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The connection ended at the move.");
            };
            await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));

            var refused = await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));

            Assert.Equal(LatticeErrorEnum.LeadershipLost, refused.Error);
        }

        await using var reopened = await ReopenAsync(provider);
        Assert.Equal(Stored - deleted.Count, StoredKeys(reopened).Length);
    }

    // Every removal read from the journal is in the base once the last save committed. A reopen before another
    // checkpoint replays the deletes over a base that lost their rows.
    [Fact]
    public async Task A_move_that_fails_definitely_after_the_last_save_gives_back_nothing_and_a_reopen_before_another_checkpoint_holds_no_deleted_entity()
    {
        var provider = new ControlledProvider();
        var deleted = new List<long>();
        ulong based;
        await using (var master = await OpenAsync(provider))
        {
            based = provider.Head.BaseSequence;
            deleted.AddRange(await FillThePageAsync(master, provider));
            using (FillTheBudget(master))
            {
                deleted.AddRange((await DeleteAsync(master, provider, Page + 1, Page + 1)).RootIds);
                deleted.AddRange((await DeleteAsync(master, provider, Page + 2, Page + 2)).RootIds);
            }

            provider.Moving = _ =>
            {
                provider.Moving = null;
                throw new LatticeException(LatticeErrorEnum.Unavailable, "The store refused the move.");
            };

            await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync().WaitAsync(Bound));

            Assert.Equal(based, provider.Head.BaseSequence);
            Assert.Null(master.UnlistedSince);
            Assert.Equal(0, RowsOf(provider, deleted));
        }

        await using (var reopened = await ReopenAsync(provider))
        {
            Assert.Equal(Stored - deleted.Count, StoredKeys(reopened).Length);
            Assert.Null(reopened.Set<PieceSchema.Piece>().Get(Page + 2));

            await reopened.CheckpointAsync().WaitAsync(Bound);

            Assert.Equal(0, RowsOf(provider, deleted));
            Assert.Equal(Stored - deleted.Count, provider.Base.Count);
        }

        await using var again = await ReopenAsync(provider);
        Assert.Equal(Stored - deleted.Count, StoredKeys(again).Length);
    }
}
