using Moltaro.Lattice.Replication.Load;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Following;

// Pieces of patterned data, each under an ID of its own, inserted on a master: the length of the data sets how many
// pieces of a child's buffer the transaction takes.
internal sealed class PatternedInserts
{
    private long _ids;

    // The pieces a transaction takes whose data has the length given, when that length ends no more than half a piece
    // past a whole number of pieces: the rest of the transaction is smaller than half a piece.
    public static int PiecesOf(int data) => (data / TransferBuffer.PieceSize) + 1;

    public PieceSchema.Piece Next(int data) => PieceSchema.Patterned(++_ids, data);

    // Inserts a piece of the length given on the master, waits until its one child has applied it and acknowledged it,
    // and checks every byte of it on the child.
    public async Task InsertAsync(EngineDatabase master, EngineDatabase child, int data)
    {
        var piece = Next(data);
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(piece).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound).AsTask().WaitAsync(Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        Assert.True(piece.Data.AsSpan().SequenceEqual(child.Set<PieceSchema.Piece>().Get(piece.Id)?.Data), $"The data of the piece {piece.Id} differs on the child.");
    }
}
