using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints.Breaker;

// A base that lost the row of an entity and still holds the row of one deleted before its position, which the store
// should have removed: the count of the entity type is what the position saved, so the check of the counts after
// recovery (docs/decisions/checkpoint-and-journal.md) does not see it; open question Q91 in docs/work/open-questions.md.
public sealed class SubstitutedRowProbes
{
    private const string NotDetected = "A substitution that keeps every count is not detected yet: open question Q91.";

    // Pieces 1 to 3 are saved; piece 3 is deleted and a second checkpoint removes its row. The store then loses the
    // row of piece 1 and holds that of piece 3 again. With a tail, piece 4 is inserted after the base.
    [Theory(Skip = NotDetected)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_base_that_lost_one_row_and_kept_one_it_should_have_removed_never_opens_Ready_with_an_entity_missing(bool tail)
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
            var third = provider.Base.MaxBy(row => row.Value.RootId);
            await pieces.DeleteAsync(3L);
            await master.CheckpointAsync();
            Assert.False(provider.Base.ContainsKey(third.Key));
            Assert.Equal(provider.Head.Sequence, provider.Head.BaseSequence);

            provider.Base[third.Key] = third.Value;
            Assert.True(provider.Base.Remove(provider.Base.MinBy(row => row.Value.RootId).Key));
            if (tail)
            {
                await pieces.InsertAsync(PieceSchema.Of(4, 4));
            }
        }

        await using var reopened = EngineDatabase.Create(provider.Options(), new EngineTestInputs { DisableBackgroundMaintenance = true });
        var failure = await Record.ExceptionAsync(() => reopened.OpenAsync().AsTask().WaitAsync(Bound));

        if (failure is null)
        {
            var held = reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order();
            Assert.Fail($"The master opened {reopened.State} at {reopened.Position} with the pieces [{string.Join(", ", held)}]: piece 1, never deleted, is missing, and piece 3, deleted, is back.");
        }

        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(failure).Error);
    }
}
