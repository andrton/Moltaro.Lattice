using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.TestSupport.Persistence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes;

// What begins while a told group holds the store: the first load of a child, the return of another, a checkpoint and a crash.
public sealed class BesideAToldGroupProbes
{
    private const int Large = 200_000;

    private readonly StoreWithStandby _store = new();

    // No clock moves while the child loads or comes back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_loads_and_another_returns_beside_a_told_group_and_both_and_the_saved_base_get_it_once(bool reaches)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var returning = await _store.OpenChildAsync(master, link.Address);
        var pieces = master.Set<PieceSchema.Piece>();
        for (var key = 1; key <= 4; key++)
        {
            await pieces.InsertAsync(PieceSchema.Patterned(key, 1_000)).AsTask().WaitAsync(Bound);
        }

        await master.CheckpointAsync().WaitAsync(Bound);
        await pieces.ReplaceAsync(PieceSchema.Patterned(4, 2_000)).AsTask().WaitAsync(Bound);
        _store.LoseStandby(reaches);
        using var batch = master.CreateWriteBatch();
        batch.Replace(PieceSchema.Patterned(1, Large));
        batch.Delete("Piece", 2L);
        batch.Insert(PieceSchema.Patterned(9, Large));
        var id = await _store.TellAsync(master, batch.CommitAsync().AsTask());

        await using var loading = await _store.OpenChildAsync(master);
        link.Cut();
        await Returning.ResumedAsync(returning, link);
        var saved = await master.CheckpointAsync().WaitAsync(Bound);
        Assert.Equal(5UL, saved.Position);
        var crashed = _store.Provider.Copy();
        await _store.PassWindowsAsync(loading, windows: 1);
        await master.CheckpointAsync().WaitAsync(Bound);
        EngineDatabase[] nodes = [master, loading, returning];
        Assert.All(nodes, node => ExpectContent(node, there: false));

        // A master opened from the store as it is now decides by the store.
        await using (var after = await crashed.OpenJournalOnlyAsync(schema: null))
        {
            ExpectContent(after, reaches);
            Assert.Equal(reaches ? 6UL : 5UL, after.Position.Sequence);
        }

        _store.ReturnStandby();

        // A new write beside the told group can be refused at the end of a window although the standby is back.
        await _store.DriveAsync(() => master.GetLocalStatus() is { Reason: LatticeStatusReasonEnum.None, QueuedWrites: 0 }, "The told write was not settled.");
        var last = await _store.DriveToResultAsync(loading.Set<PieceSchema.Piece>().UpsertAsync(PieceSchema.Patterned(3, 1_000)).AsTask());
        Assert.Equal(reaches ? 7UL : 6UL, last.Position.Sequence);
        foreach (var node in nodes)
        {
            await node.WaitForPositionAsync(last.Position, Bound).AsTask().WaitAsync(Bound);
            ExpectContent(node, reaches);
        }

        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(last.Position.Sequence, (await master.CheckpointAsync().WaitAsync(Bound)).Position);
        await loading.CloseAsync().AsTask().WaitAsync(Bound);
        await returning.CloseAsync().AsTask().WaitAsync(Bound);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await using var reopened = await _store.OpenAsync();
        ExpectContent(reopened, reaches);
    }

    private static void ExpectContent(EngineDatabase node, bool there)
    {
        var expected = new Dictionary<long, int> { [1] = there ? Large : 1_000, [3] = 1_000, [4] = 2_000 };
        expected.Add(there ? 9 : 2, there ? Large : 1_000);
        var held = node.Set<PieceSchema.Piece>().Enumerate().ToDictionary(piece => piece.Id, piece => piece.Data!);
        Assert.Equal(expected.Keys.Order(), held.Keys.Order());
        Assert.All(expected, piece => Assert.True(PieceSchema.Patterned(piece.Key, piece.Value).Data.AsSpan().SequenceEqual(held[piece.Key]), $"Piece {piece.Key} is not what was sent."));
    }
}
