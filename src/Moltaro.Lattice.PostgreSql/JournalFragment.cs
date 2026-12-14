using System.Buffers;

namespace Moltaro.Lattice.PostgreSql;

// A replay payload can exceed both a PostgreSQL field and a single managed array.
// The reader links the owned fields of just one entry before handing it to the engine.
internal sealed class JournalFragment : ReadOnlySequenceSegment<byte>
{
    public JournalFragment(byte[] bytes)
    {
        Memory = bytes;
    }

    public JournalFragment Append(byte[] bytes)
    {
        var next = new JournalFragment(bytes) { RunningIndex = RunningIndex + Memory.Length };
        Next = next;
        return next;
    }
}
