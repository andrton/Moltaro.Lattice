using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.DurableMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// Large writes of a child, alone and in a batch, that are told together while the same child goes on sending: what is
// published is what it sent first.
public sealed class ForwardedContentProbes
{
    // Many frames of a request, each value stored out of line.
    private const int Large = 700_000;

    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Told_writes_of_a_child_are_published_whole_however_much_it_sends_meanwhile_and_answer_a_repeat_over_a_new_connection(bool reaches, bool reconnects)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await _store.OpenChildAsync(master, link.Address);
        await using var other = await _store.OpenChildAsync(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(9, 8)).AsTask().WaitAsync(Bound);

        // Held behind one more commit, the write and the batch go to the store together.
        using var held = new HeldEngineCallback();
        _store.LoseStandbyAfterTheNextCommit(held, reaches);
        var before = master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(100, 8)).AsTask();
        await held.ReachedAsync(before);
        var (alone, aloneId) = await SendAsync(child, batched: false);
        var (batched, batchedId) = await SendAsync(child, batched: true);
        await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 3, () => $"{master.Counters.QueuedWrites} writes wait at the master, not 3.");
        held.Release();
        await before.WaitAsync(Bound);
        await _store.DriveToFailureAsync(alone, LatticeErrorEnum.IndeterminateOutcome, aloneId);
        await FailureAsync(batched, LatticeErrorEnum.IndeterminateOutcome, batchedId);

        for (var window = 0; window < 3; window++)
        {
            var more = Enumerable.Range(0, 4).Select(place => child.Set<PieceSchema.Piece>()
                .UpsertAsync(PieceSchema.Patterned(20 + place, Large + (window * 1_000))).AsTask()).ToArray();
            await Eventually.HoldsAsync(() => master.Counters.QueuedWrites == 6, () => $"Beside the told group {master.Counters.QueuedWrites - 2} writes wait at the master, not 4.");
            await _store.DriveAsync(Task.WhenAll(more));
            Assert.All(more, write => Assert.Equal(LatticeErrorEnum.Unavailable, (write.Exception?.InnerException as LatticeException)?.Error));
        }

        if (reconnects)
        {
            link.Cut();
            await Returning.ResumedAsync(child, link);
        }

        var (aloneAgain, _) = await SendAsync(child, batched: false, aloneId);
        var (batchedAgain, _) = await SendAsync(child, batched: true, batchedId);

        // The mark goes over the connection of the repeats, behind them: they have joined at the master when it is refused.
        await _store.PassWindowsAsync(child, windows: 1);
        Assert.False(aloneAgain.IsCompleted || batchedAgain.IsCompleted, "A repeat ended before the write was settled.");
        _store.ReturnStandby();
        if (reaches)
        {
            Assert.Equal(3UL, (await _store.DriveToResultAsync(aloneAgain)).Position.Sequence);
            Assert.Equal(4UL, (await _store.DriveToResultAsync(batchedAgain)).Position.Sequence);
        }
        else
        {
            await _store.DriveToFailureAsync(aloneAgain, LatticeErrorEnum.Unavailable, aloneId);
            await _store.DriveToFailureAsync(batchedAgain, LatticeErrorEnum.Unavailable, batchedId);
        }

        var last = await _store.DriveToResultAsync(child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(50, 4)).AsTask());
        Assert.Equal(reaches ? 5UL : 3UL, last.Position.Sequence);
        Assert.Equal(1, _store.Sends(aloneId));
        Assert.Equal(1, _store.Sends(batchedId));
        foreach (var node in new[] { master, child, other })
        {
            await node.WaitForPositionAsync(last.Position, Bound).AsTask().WaitAsync(Bound);
            ExpectSent(node, reaches);
        }

        await child.CloseAsync().AsTask().WaitAsync(Bound);
        await other.CloseAsync().AsTask().WaitAsync(Bound);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await using var reopened = await _store.OpenAsync();
        ExpectSent(reopened, reaches);
    }

    // Piece 1 alone, or pieces 2 and 3 with the delete of piece 9. What the caller gave it overwrites once the call has ended.
    private async Task<(Task<LatticeWriteResult> Write, LatticeOperationId Id)> SendAsync(EngineDatabase child, bool batched, LatticeOperationId repeatOf = default)
    {
        var given = _store.WritesWithId;
        var write = batched ? BatchAsync(child, repeatOf) : AloneAsync(child, repeatOf);
        if (!repeatOf.IsValid)
        {
            await Eventually.HoldsAsync(() => _store.WritesWithId > given, "The child gave the write no ID.");
        }

        return (write, _store.LastId);
    }

    private static async Task<LatticeWriteResult> AloneAsync(EngineDatabase child, LatticeOperationId repeatOf)
    {
        var piece = PieceSchema.Patterned(1, Large);
        try
        {
            return await (repeatOf.IsValid
                ? child.Set<PieceSchema.Piece>().UpsertAsync(piece, repeatOf)
                : child.Set<PieceSchema.Piece>().UpsertAsync(piece)).AsTask().WaitAsync(Bound);
        }
        finally
        {
            Array.Clear(piece.Data!);
        }
    }

    private static async Task<LatticeWriteResult> BatchAsync(EngineDatabase child, LatticeOperationId repeatOf)
    {
        PieceSchema.Piece[] pieces = [PieceSchema.Patterned(2, Large), PieceSchema.Patterned(3, Large + 1)];
        using var batch = child.CreateWriteBatch();
        batch.Upsert(pieces[0]);
        batch.Delete("Piece", 9L);
        batch.Upsert(pieces[1]);
        try
        {
            return await (repeatOf.IsValid ? batch.CommitAsync(repeatOf) : batch.CommitAsync()).AsTask().WaitAsync(Bound);
        }
        finally
        {
            Array.Clear(pieces[0].Data!);
            Array.Clear(pieces[1].Data!);
        }
    }

    private static void ExpectSent(EngineDatabase node, bool reaches)
    {
        var pieces = node.Set<PieceSchema.Piece>();
        for (var key = 1L; key <= 3; key++)
        {
            var expected = reaches ? PieceSchema.Patterned(key, key == 3 ? Large + 1 : Large).Data : null;
            Assert.True(expected.AsSpan().SequenceEqual(pieces.Get(key)?.Data), $"Piece {key} is not what the child sent.");
        }

        Assert.Equal(reaches, pieces.Get(9L) is null);
        Assert.All(Enumerable.Range(20, 4), key => Assert.Null(pieces.Get((long)key)));
        Assert.NotNull(pieces.Get(50L));
    }
}
