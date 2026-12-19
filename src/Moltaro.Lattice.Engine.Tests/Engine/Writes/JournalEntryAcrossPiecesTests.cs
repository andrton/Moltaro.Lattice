using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication.Load;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Writes;

// A durable write whose journal entry crosses the boundaries of its pieces (TransferBuffer.PieceSize), inside its
// header, the envelope of an effect, the length of an image, an image or a character of a text, commits with every
// byte, leaves the budget at rest and reopens as written (docs/design/write-path.md, "The refusal").
public sealed class JournalEntryAcrossPiecesTests
{
    private const int PieceSize = TransferBuffer.PieceSize;

    private const long Kept = 2;

    // The first piece of the entry holds `first` bytes, which places the first boundary inside the header (1 to 63),
    // the envelope of the effect (64 to 88), the length of the image (89 to 96), or the image; `later` full pieces
    // follow.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(4, 1)]
    [InlineData(63, 1)]
    [InlineData(64, 1)]
    [InlineData(65, 1)]
    [InlineData(88, 1)]
    [InlineData(89, 1)]
    [InlineData(96, 1)]
    [InlineData(97, 1)]
    [InlineData(99, 1)]
    [InlineData(101, 1)]
    [InlineData(150, 1)]
    [InlineData(200, 1)]
    [InlineData(4096, 1)]
    [InlineData(PieceSize - 33, 1)]
    [InlineData(PieceSize - 32, 1)]
    [InlineData(PieceSize - 1, 1)]
    [InlineData(PieceSize, 1)]
    [InlineData(PieceSize - 1, 0)]
    [InlineData(PieceSize, 0)]
    [InlineData(1, 2)]
    [InlineData(150, 3)]
    public async Task An_insert_whose_entry_crosses_piece_boundaries_commits_leaves_the_budget_at_rest_and_reopens_with_every_byte(int first, int later)
    {
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        var target = first + ((long)later * PieceSize);
        PieceSchema.Piece expected;
        await using (var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            const int Probe = 70_000;
            var probe = await pieces.InsertAsync(PieceSchema.Patterned(10, Probe)).AsTask().WaitAsync(Bound);
            var data = checked((int)(Probe + target - provider.EffectsAt(probe.Position.Sequence).Length));
            expected = PieceSchema.Patterned(11, data);

            var written = await pieces.InsertAsync(expected).AsTask().WaitAsync(Bound);

            Assert.Equal(target, provider.EffectsAt(written.Position.Sequence).Length);
            master.DrainRetired();
            ExpectAtRest(master, allocator);
        }

        await using var reopened = await DurableMaster.OpenWithFourSegmentsAsync(provider, null);
        Assert.Equal(expected.Data, reopened.Set<PieceSchema.Piece>().Get(11L)?.Data);
    }

    // A partial update whose text of characters of three or four bytes in UTF-8 crosses the first piece boundary,
    // the boundary falling `phase` bytes into one character: the encoder asks for four bytes at a time
    // (Replication.Protocol.WriteUtf8) and is handed the start of the next piece when the rest of the first is shorter.
    [Theory]
    [InlineData("€", 0)]
    [InlineData("€", 1)]
    [InlineData("€", 2)]
    [InlineData("😀", 0)]
    [InlineData("😀", 1)]
    [InlineData("😀", 2)]
    [InlineData("😀", 3)]
    public async Task A_partial_update_whose_text_of_multibyte_characters_crosses_a_piece_boundary_commits_at_rest_and_reopens_with_its_text(string character, int phase)
    {
        var provider = new ControlledProvider();
        var allocator = new CountingNativeAllocator();
        var width = System.Text.Encoding.UTF8.GetByteCount(character);
        string text;
        await using (var master = await DurableMaster.OpenWithFourSegmentsAsync(provider, PieceSchema.Schema, allocator))
        {
            var pieces = master.Set<PieceSchema.Piece>();
            await pieces.InsertAsync(PieceSchema.Of(Kept, 8)).AsTask().WaitAsync(Bound);

            // The bytes before the text: the entry of an update to ten characters is those, the text and the digest.
            var probe = await AssignNameAsync(pieces, string.Concat(Enumerable.Repeat(character, 10)));
            var before = provider.EffectsAt(probe).Length - (10 * width) - 32;

            const int Whole = 50;
            var first = before + (Whole * width) + phase;
            var textBytes = checked((int)(PieceSize + first - before - 32));
            var characters = Whole + 10;
            text = string.Concat(Enumerable.Repeat(character, characters)) + new string('a', textBytes - (characters * width));

            var position = await AssignNameAsync(pieces, text);

            Assert.Equal(PieceSize + first, provider.EffectsAt(position).Length);
            Assert.Equal(text, pieces.Get(Kept)?.Name);
            master.DrainRetired();
            ExpectAtRest(master, allocator);
        }

        await using var reopened = await DurableMaster.OpenWithFourSegmentsAsync(provider, null);
        Assert.Equal(text, reopened.Set<PieceSchema.Piece>().Get(Kept)?.Name);
    }

    private static async Task<ulong> AssignNameAsync(ILatticeSet<PieceSchema.Piece> pieces, string name)
    {
        var update = pieces.CreateUpdate(Kept);
        update.Assign("Name", name);
        return (await update.CommitAsync().AsTask().WaitAsync(Bound)).Position.Sequence;
    }
}
