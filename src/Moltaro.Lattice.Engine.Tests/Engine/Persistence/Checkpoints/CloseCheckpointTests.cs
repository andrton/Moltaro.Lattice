using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Checkpoints;

// The checkpoint of a graceful close, the shutdown checkpoint of PostgreSQL: the close of a Durable
// master finishes the checkpoint in progress without its pauses, then saves what the base is still
// missing, so that the next open replays no journal. A failed save loses nothing: the journal stays
// (docs/design/checkpoint-and-load.md, "Checkpoint").
public sealed class CloseCheckpointTests
{
    [Fact]
    public async Task A_graceful_close_saves_what_the_base_is_missing_so_that_the_reopen_replays_no_journal()
    {
        var provider = new ControlledProvider();
        LatticeRevision ada;
        LatticePosition last;
        await using (var master = await LatticeDatabase.OpenAsync(Options(provider, bytes: long.MaxValue)))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            for (var id = 1; id <= 3; id++)
            {
                await pieces.InsertAsync(PieceSchema.Of(id, 4));
            }

            await pieces.ReplaceAsync(PieceSchema.Of(1, 8));
            await pieces.DeleteAsync(3L);
            Assert.True(pieces.TryGet(1L, out _, out ada));
            last = master.Position;
            Assert.Empty(provider.Moves);
        }

        Assert.Equal([5UL], provider.Moves);
        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        var recovery = Assert.NotNull(reopened.Recovery);
        Assert.Equal(2, recovery.BaseRoots);
        Assert.Equal(0, recovery.Entries);
        Assert.Equal(last, reopened.Position);
        var reopenedPieces = reopened.Set<PieceSchema.Piece>();
        Assert.True(reopenedPieces.TryGet(1L, out var piece, out var revision));
        Assert.Equal(ada, revision);
        Assert.Equal(8, piece.Name.Length);
        Assert.Equal([1L, 2L], reopenedPieces.Enumerate().Select(saved => saved.Id).Order());
    }

    [Fact]
    public async Task A_close_finishes_the_checkpoint_in_progress_without_its_pause_and_then_saves_the_rest()
    {
        // The save of the first checkpoint seems to take a minute of the checkpoint's clock, whose timers
        // only the test delivers: its pause of a minute ends only by the close.
        var time = new ControlledTime();
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Saving = async (saves, _) =>
            {
                if (saves == 0)
                {
                    saving.SetResult();
                    await release.Task;
                    time.Advance(TimeSpan.FromMinutes(1));
                }
            },
        };
        var master = EngineDatabase.Create(Options(provider, bytes: 1), new EngineTestInputs { CheckpointTime = time });
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
        await saving.Task.WaitAsync(Bound);
        await pieces.InsertAsync(PieceSchema.Of(2, 4)).AsTask().WaitAsync(Bound);

        var closing = master.CloseAsync();
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        release.SetResult();
        await closing.AsTask().WaitAsync(Bound);

        Assert.Equal([1UL, 2UL], provider.Moves);
        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        Assert.Equal(0, Assert.NotNull(reopened.Recovery).Entries);
        Assert.Equal([1L, 2L], reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
    }

    [Fact]
    public async Task A_close_whose_checkpoint_fails_completes_and_the_reopen_replays_the_journal_it_left()
    {
        var provider = new ControlledProvider
        {
            Saving = (_, _) => throw new LatticeException(LatticeErrorEnum.Unavailable, "The store went away."),
        };
        var master = await LatticeDatabase.OpenAsync(Options(provider, bytes: long.MaxValue));
        var pieces = master.Set<PieceSchema.Piece>();
        await pieces.InsertAsync(PieceSchema.Of(1, 4));
        await pieces.InsertAsync(PieceSchema.Of(2, 4));

        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Assert.Empty(provider.Moves);
        Assert.Empty(provider.Base);

        provider.Saving = null;
        await using var reopened = await CheckpointMaster.ReopenAsync(provider);
        var recovery = Assert.NotNull(reopened.Recovery);
        Assert.Equal(0, recovery.BaseRoots);
        Assert.Equal(2, recovery.Entries);
        Assert.Equal([1L, 2L], reopened.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).Order());
    }

    [Fact]
    public async Task A_close_with_nothing_unsaved_saves_and_moves_nothing()
    {
        var provider = new ControlledProvider();
        await using (var master = await LatticeDatabase.OpenAsync(Options(provider, bytes: long.MaxValue)))
        {
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4));
        }

        Assert.Equal([1UL], provider.Moves);
        await using (await LatticeDatabase.OpenAsync(Options(provider, bytes: long.MaxValue, schema: false)))
        {
        }

        Assert.Single(provider.Saves);
        Assert.Equal([1UL], provider.Moves);
    }

    // A checkpoint starts on the journal size given; the age trigger is a day away.
    private static LatticeDatabaseOptions Options(ControlledProvider provider, long bytes, bool schema = true) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceProvider = provider,
        Schema = schema ? PieceSchema.Schema : null,
        OpenTimeout = Bound,
        CheckpointJournalBytes = bytes,
        CheckpointAge = TimeSpan.FromDays(1),
    };
}
