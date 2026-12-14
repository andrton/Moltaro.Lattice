using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Storage.Text;

// The bytes of a text of at most TextSlot.ShortBytes bytes, zero after its end.
internal readonly record struct ShortText(ulong Low, ulong High)
{
    public static ShortText Of(ref TextPieces pieces)
    {
        Span<byte> bytes = stackalloc byte[TextSlot.ShortBytes];
        bytes.Clear();
        var at = 0;
        pieces.Restart();
        for (var piece = pieces.Next(); !piece.IsEmpty; piece = pieces.Next())
        {
            piece.CopyTo(bytes[at..]);
            at += piece.Length;
        }

        return new ShortText(MemoryMarshal.Read<ulong>(bytes), MemoryMarshal.Read<ulong>(bytes[sizeof(ulong)..]));
    }
}
