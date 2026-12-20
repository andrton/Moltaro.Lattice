using System.Buffers;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Engine.Writes.Journaling;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Tests.Engine.Writes;

// The buffer of a journal entry (docs/design/write-path.md, "The refusal"): its pieces follow from its length
// alone, so what they charge is known when the write is prepared, and a request the rest of a piece cannot hold
// still lands in order. The requests below are those of an encoding, and some cross the end of a piece.
public sealed class JournalBufferTests
{
    private static readonly int[] Requests = [64, 25, 8, 4, 700, 1, TransferBuffer.PieceSize - 3, 32];

    [Theory]
    [InlineData(121)]
    [InlineData(TransferBuffer.PieceSize)]
    [InlineData(TransferBuffer.PieceSize + 1)]
    [InlineData((3 * TransferBuffer.PieceSize) - 7)]
    public void Requests_that_cross_the_end_of_a_piece_land_in_order_and_the_pieces_charge_what_the_length_gives(int length)
    {
        var expected = new byte[length];
        for (var index = 0; index < length; index++)
        {
            expected[index] = (byte)((index * 31) + 7);
        }

        var buffer = new JournalBuffer(length, charged: true);
        var written = 0;
        for (var turn = 0; written < length; turn++)
        {
            var size = Math.Min(Requests[turn % Requests.Length], length - written);
            expected.AsSpan(written, size).CopyTo(buffer.GetSpan(size));
            buffer.Advance(size);
            written += size;
        }

        var sequence = buffer.Sequence;
        var charge = 0L;
        foreach (var piece in sequence)
        {
            charge += MemoryBudget.ArrayBytes<byte>(piece.Length);
        }

        Assert.Equal(expected, sequence.ToArray());
        Assert.Equal(JournalBuffer.Charge(length), charge);
    }
}
