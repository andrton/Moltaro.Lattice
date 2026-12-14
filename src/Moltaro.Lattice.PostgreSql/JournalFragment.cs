using System.Buffers;

namespace Moltaro.Lattice.PostgreSql;

// A replay payload can exceed both a PostgreSQL field and a single managed array.
// The reader links the fields of one entry. Its first field may borrow the
// enumerator's buffer until the engine advances to the next entry.
internal sealed class JournalFragment : ReadOnlySequenceSegment<byte>
{
    public JournalFragment(ReadOnlyMemory<byte> bytes)
    {
        Memory = bytes;
    }

    public JournalFragment Append(ReadOnlyMemory<byte> bytes)
    {
        var next = new JournalFragment(bytes) { RunningIndex = RunningIndex + Memory.Length };
        Next = next;
        return next;
    }
}
