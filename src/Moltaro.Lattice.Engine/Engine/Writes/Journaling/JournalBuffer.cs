using System.Buffers;
using Moltaro.Lattice.Replication.Load;
using Moltaro.Lattice.Storage.Budgeting;

namespace Moltaro.Lattice.Engine.Writes.Journaling;

// The bytes of one journal entry in pieces that follow from its length alone (Charge), made at once, so that what
// they charge is reserved when the write is prepared and the encoding takes nothing new. A request the rest of a
// piece cannot hold is written at the start of the next one and moved into place by Advance. Only the publishing
// thread writes, then the provider borrows the sequence; the first segment owns the charge until it returns.
internal sealed class JournalBuffer : ReadOnlySequenceSegment<byte>, IBufferWriter<byte>
{
    private readonly byte[] _bytes;

    private readonly bool _charged;

    private JournalBuffer _tail;

    // Whether the last request was handed the start of the piece after the tail.
    private bool _staged;

    // The pieces of an entry of the length given, charged to the budget when the preparation of its write
    // reserved them.
    public JournalBuffer(long length, bool charged)
        : this(new byte[FirstPiece(length)])
    {
        _charged = charged;
        var last = this;
        for (var piece = 0L; piece < LaterPieces(length); piece++)
        {
            var next = new JournalBuffer(new byte[TransferBuffer.PieceSize])
            {
                RunningIndex = last.RunningIndex + last._bytes.Length,
            };
            last.Next = next;
            last = next;
        }
    }

    private JournalBuffer(byte[] bytes)
    {
        _bytes = bytes;
        _tail = this;
    }

    public ReadOnlySequence<byte> Sequence => new(this, 0, _tail, _tail.Memory.Length);

    // What the pieces of an entry of the length given charge: the first holds what pieces of PieceSize leave over,
    // every later one is a full piece, which holds any request (TransferBuffer.PieceSize).
    public static long Charge(long length) =>
        MemoryBudget.ArrayBytes<byte>(FirstPiece(length)) + (LaterPieces(length) * MemoryBudget.ArrayBytes<byte>(TransferBuffer.PieceSize));

    public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        var tail = _tail;
        var free = tail._bytes.Length - tail.Memory.Length;
        _staged = false;
        if (free >= Math.Max(1, sizeHint))
        {
            return tail._bytes.AsMemory(tail.Memory.Length);
        }

        var next = (JournalBuffer?)tail.Next ?? throw Journal.LengthDefect();
        if (free == 0)
        {
            _tail = next;
        }
        else
        {
            _staged = true;
        }

        return next._bytes;
    }

    public void Advance(int count)
    {
        var tail = _tail;
        if (!_staged)
        {
            tail.Memory = tail._bytes.AsMemory(0, tail.Memory.Length + count);
            return;
        }

        // Written at the start of the next piece: its first bytes fill the rest of the tail, and the others move
        // to the start of the next piece.
        _staged = false;
        var next = (JournalBuffer)tail.Next!;
        var free = tail._bytes.Length - tail.Memory.Length;
        var first = Math.Min(free, count);
        next._bytes.AsSpan(0, first).CopyTo(tail._bytes.AsSpan(tail.Memory.Length));
        tail.Memory = tail._bytes.AsMemory(0, tail.Memory.Length + first);
        if (count > free)
        {
            next._bytes.AsSpan(free, count - free).CopyTo(next._bytes);
            next.Memory = next._bytes.AsMemory(0, count - free);
            _tail = next;
        }
    }

    // Gives back what the pieces charge, when the preparation of the write reserved it: the pieces follow from the
    // length it measured, so this is that charge whatever the encoding wrote.
    public void Release(MemoryBudget budget)
    {
        if (!_charged)
        {
            return;
        }

        var bytes = 0L;
        for (var piece = this; piece is not null; piece = (JournalBuffer?)piece.Next)
        {
            bytes += MemoryBudget.ArrayBytes<byte>(piece._bytes.Length);
        }

        budget.Release(bytes);
    }

    private static long LaterPieces(long length) => (length - 1) / TransferBuffer.PieceSize;

    private static int FirstPiece(long length) => (int)(length - (LaterPieces(length) * TransferBuffer.PieceSize));
}
