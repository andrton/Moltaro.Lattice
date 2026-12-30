using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A group whose callers were told is published as it was sent, on the master and on a child, although the callers have gone
// on with what they gave.
public sealed class ToldContentTests
{
    // Stored out of line, and more than one frame of a request.
    private const int DataLength = 100_000;

    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_told_partial_update_is_published_as_it_was_sent_and_its_repeat_gets_the_results_of_its_commands(bool inABatch, bool throughAChild)
    {
        await using var master = await _store.OpenAsync(UpdateSchema.Schema, listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var node = throughAChild ? child : master;
        await master.Set<UpdateItem>().InsertAsync(UpdateSchema.Item("ada")).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        using var sent = new Request(node, inABatch);
        var id = await _store.TellAsync(master, sent.CommitAsync(default));
        sent.Overwrite();

        using var repeated = new Request(node, inABatch);
        var repeat = repeated.CommitAsync(id);
        _store.ReturnStandby();
        var result = await _store.DriveToResultAsync(repeat);
        Assert.Equal(2UL, result.Position.Sequence);
        Assert.False(repeated.Existing.Changed);
        Assert.True(repeated.Added.Changed);

        // The call that was told ended without a result, and gets none later.
        Assert.Throws<InvalidOperationException>(() => sent.Added.Changed);
        await child.WaitForPositionAsync(result.Position, Bound).AsTask().WaitAsync(Bound);
        foreach (var each in new[] { master, child })
        {
            var ada = each.Set<UpdateItem>().Get("ada")!;
            Assert.Equal(["guest", "Member"], ada.Tags!.Order(StringComparer.OrdinalIgnoreCase));
            Assert.Equal(Request.DataOf("ada"), ada.Data);
            Assert.Equal(inABatch ? Request.DataOf("bob") : null, each.Set<UpdateItem>().Get("bob")?.Data);
        }

        Assert.Equal(1, _store.Sends(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_told_write_with_a_value_stored_out_of_line_is_published_whole(bool throughAChild)
    {
        await using var master = await _store.OpenAsync(listens: true);
        await using var child = await _store.OpenChildAsync(master);
        var piece = PieceSchema.Patterned(1, DataLength);
        _store.LoseStandby();
        await _store.TellAsync(master, (throughAChild ? child : master).Set<PieceSchema.Piece>().InsertAsync(piece).AsTask());
        Array.Clear(piece.Data!);

        _store.ReturnStandby();
        var later = await _store.DriveToResultAsync(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask());
        Assert.Equal(2UL, later.Position.Sequence);
        await child.WaitForPositionAsync(later.Position, Bound).AsTask().WaitAsync(Bound);
        foreach (var each in new[] { master, child })
        {
            Assert.Equal(PieceSchema.Patterned(1, DataLength).Data, each.Set<PieceSchema.Piece>().Get(1L)?.Data);
        }
    }

    // The master still holds what the batch gave it, so the memory for it is not free before the write is settled.
    [Fact]
    public async Task A_told_batch_is_charged_for_its_input_until_the_store_says_what_became_of_it()
    {
        const int Length = 1_000_000;
        await using var master = await _store.OpenAsync();
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Patterned(1, Length)).AsTask().WaitAsync(Bound);
        var before = master.Budget.Charged;
        using var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Patterned(2, Length));
        _store.LoseStandby(reaches: false);
        var commit = batch.CommitAsync().AsTask();
        await _store.NotConfirmedAsync();
        var sent = master.Budget.Charged;
        Assert.True(sent - before > Length, $"The batch of {Length:N0} bytes is charged with {sent - before:N0}.");

        await _store.TellAsync(master, commit);
        var told = master.Budget.Charged;
        Assert.True(sent - told < Length / 2, $"The batch gave back {sent - told:N0} bytes when its caller was told.");

        _store.ReturnStandby();
        await _store.DriveAsync(() => master.Counters.QueuedWrites == 0, "The told batch was not settled.");
        await Eventually.HoldsAsync(() => Math.Abs(master.Budget.Charged - before) < Length / 2,
            () => $"After the batch was settled, {master.Budget.Charged - before:N0} bytes more are charged than before it.");
    }

    // An update of the item "ada", alone or in a batch behind the insert of "bob": one command that changes nothing, one that
    // adds a tag, and data of its own.
    private sealed class Request : IDisposable
    {
        private readonly byte[] _data = DataOf("ada");
        private readonly UpdateItem _inserted = UpdateSchema.Item("bob");
        private readonly LatticeUpdate _update;
        private readonly ILatticeWriteBatch? _batch;

        public Request(EngineDatabase node, bool inABatch)
        {
            _update = node.Set("Item").CreateUpdate("ada");
            Existing = _update.SetAdd("Tags", "member");
            Added = _update.SetAdd("Tags", "guest");
            _update.Assign("Data", _data);
            if (inABatch)
            {
                _inserted.Data = DataOf("bob");
                _batch = node.CreateWriteBatch();
                _batch.Insert(_inserted);
                _batch.Update(_update);
            }
        }

        public LatticeCommandResult Existing { get; }

        public LatticeCommandResult Added { get; }

        public static byte[] DataOf(string item) => [.. Enumerable.Range(0, DataLength).Select(index => (byte)((index * 31) + item[0]))];

        // Under a new ID, or under the one given.
        public Task<LatticeWriteResult> CommitAsync(LatticeOperationId repeatOf) => (_batch, repeatOf.IsValid) switch
        {
            (null, false) => _update.CommitAsync().AsTask(),
            (null, true) => _update.CommitAsync(repeatOf).AsTask(),
            (not null, false) => _batch.CommitAsync().AsTask(),
            (not null, true) => _batch.CommitAsync(repeatOf).AsTask(),
        };

        // What a caller may do once its call has ended.
        public void Overwrite()
        {
            Array.Clear(_data);
            Array.Clear(_inserted.Data);
            _inserted.Tags!.Clear();
            Dispose();
        }

        public void Dispose() => _batch?.Dispose();
    }
}
