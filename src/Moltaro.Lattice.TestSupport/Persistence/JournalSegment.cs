using System.Buffers;

namespace Moltaro.Lattice.TestSupport.Persistence;

internal sealed class JournalSegment : ReadOnlySequenceSegment<byte>
{
    public static ReadOnlySequence<byte> Pair(byte[] first, byte[] second)
    {
        var tail = new JournalSegment { Memory = second, RunningIndex = first.Length };
        var head = new JournalSegment { Memory = first, Next = tail };
        return new ReadOnlySequence<byte>(head, 0, tail, second.Length);
    }
}
