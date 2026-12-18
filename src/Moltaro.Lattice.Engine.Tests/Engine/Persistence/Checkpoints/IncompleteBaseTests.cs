using Moltaro.Lattice.TestSupport;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// Recovery compares the count of every entity type after the journal with the count saved with the base, plus the
// inserts and less the deletes of the journal it replayed, those it skipped for a newer row included
// (docs/design/checkpoint-and-load.md): a base that lost a row never opens Ready, and a fuzzy base, whose rows
// are newer than its position, opens with every entity.
public sealed class IncompleteBaseTests
{
    // Pieces 1 to 3 are saved at the head; with a tail, piece 4 is inserted after the base. The row of the first
    // root saved, piece 1, which the tail does not touch, is then lost.
    [Theory(Skip = ReviewFixes.NotImplemented)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_base_that_lost_one_row_never_opens_Ready_and_reports_Unavailable_with_or_without_a_journal_tail(bool tail)
    {
        var provider = new ControlledProvider();
        await using (var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= 3; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, 4));
            }

            await master.CheckpointAsync();
            if (tail)
            {
                await pieces.InsertAsync(PieceSchema.Of(4, 4));
            }
        }

        Assert.Equal(tail ? 4UL : 3UL, provider.Head.Sequence);
        Assert.Equal(3UL, provider.Head.BaseSequence);
        Assert.True(provider.Base.Remove(provider.Base.MinBy(row => row.Value.RootId).Key));

        await using var reopened = EngineDatabase.Create(provider.Options(), new EngineTestInputs { DisableBackgroundMaintenance = true });
        var failure = await Assert.ThrowsAsync<LatticeException>(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.NotEqual(LatticeDatabaseStateEnum.Ready, reopened.State);
        Assert.True(provider.Released);
    }

    // Each base is newer than its position for some rows, and the journal after the position holds effects that
    // the replay skips for them: an interrupted checkpoint, a delete and an insert of the same key between the
    // position and the copy, a batch that straddles the position, and writes with no effect.
    [Theory]
    [InlineData("an interrupted checkpoint")]
    [InlineData("a delete and an insert of the same key")]
    [InlineData("a batch")]
    [InlineData("writes with no effect")]
    public async Task A_fuzzy_base_reopens_Ready_with_every_entity(string history)
    {
        var provider = new ControlledProvider();
        long[] expected = history switch
        {
            "an interrupted checkpoint" => await InterruptedAsync(provider),
            "a delete and an insert of the same key" => await DeletedAndInsertedAsync(provider),
            "a batch" => await StraddlingBatchAsync(provider),
            _ => await WithoutEffectAsync(provider),
        };

        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, reopened.State);
        Assert.Equal(expected, reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
    }

    // The first save of the second checkpoint reaches the store, the second never does; a delete and an insert
    // follow in the journal.
    private static async Task<long[]> InterruptedAsync(ControlledProvider provider)
    {
        await using var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, batchRoots: 2);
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
        provider.Saving = (saves, _) => saves == 4
            ? throw new LatticeException(LatticeErrorEnum.Unavailable, "The store went away.")
            : Task.CompletedTask;
        await Assert.ThrowsAsync<LatticeException>(() => master.CheckpointAsync());
        provider.Saving = null;

        await pieces.DeleteAsync(2L);
        await pieces.InsertAsync(PieceSchema.Of(7, 2));
        return [1, 3, 4, 5, 6, 7];
    }

    // Between the position and the copy pieces 1 and 2 are deleted and 2 is inserted again.
    private static async Task<long[]> DeletedAndInsertedAsync(ControlledProvider provider)
    {
        EngineDatabase? running = null;
        await using var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, beforeCopy: async token =>
        {
            var pieces = running!.Set<PieceSchema.Piece>();
            await pieces.DeleteAsync(1L, token);
            await pieces.DeleteAsync(2L, token);
            await pieces.InsertAsync(PieceSchema.Of(2, 3), token);
        });

        for (var id = 1; id <= 3; id++)
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(id, 1));
        }

        running = master;
        Assert.Equal(3UL, (await master.CheckpointAsync()).Position);
        return [2, 3];
    }

    // After the first save of the second checkpoint, which holds pieces 1 and 2, one batch deletes 1, changes 4,
    // not copied yet, and inserts 5.
    private static async Task<long[]> StraddlingBatchAsync(ControlledProvider provider)
    {
        await using var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, batchRoots: 2);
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

        provider.Saving = async (saves, token) =>
        {
            if (saves == 2)
            {
                using var batch = master.CreateWriteBatch();
                batch.Delete<PieceSchema.Piece>(1L);
                batch.Replace(PieceSchema.Of(4, 3));
                batch.Insert(PieceSchema.Of(5, 3));
                await batch.CommitAsync(token);
            }
        };

        await master.CheckpointAsync();
        provider.Saving = null;
        return [2, 3, 4, 5];
    }

    // A delete of a key that does not exist between the position and the copy, and again in the journal after
    // the base.
    private static async Task<long[]> WithoutEffectAsync(ControlledProvider provider)
    {
        EngineDatabase? running = null;
        await using var master = await CheckpointMaster.OpenAsync(provider, PieceSchema.Schema, beforeCopy: async token =>
        {
            if (running is not null)
            {
                Assert.False((await running.Set<PieceSchema.Piece>().DeleteAsync(9L, token)).Changed);
            }
        });

        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 1));
        await pieces.InsertAsync(PieceSchema.Of(2, 1));
        await master.CheckpointAsync();
        await pieces.ReplaceAsync(PieceSchema.Of(1, 2));
        running = master;
        await master.CheckpointAsync();
        Assert.False((await pieces.DeleteAsync(9L)).Changed);
        return [1, 2];
    }
}
