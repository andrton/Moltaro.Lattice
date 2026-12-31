using System.Buffers.Binary;
using System.Text;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures;

// Answers of PostgreSQL gathered into one piece, with a notice behind the end of each (NetworkProxy.JoinAnswers). The parts
// begin with a new message and can end within one.
internal sealed class JoinedAnswers(int answers, string notice)
{
    private const int HeadBytes = 5;

    private readonly MemoryStream _parts = new();

    // The piece once the last of the answers has ended, null before.
    public byte[]? Add(ReadOnlySpan<byte> part)
    {
        _parts.Write(part);
        ReadOnlySpan<byte> rest = _parts.GetBuffer().AsSpan(0, (int)_parts.Length);
        var joined = new MemoryStream();
        var ended = 0;
        while (rest.Length >= HeadBytes)
        {
            // The length of a message counts itself and not the byte of its kind before it.
            var length = 1 + BinaryPrimitives.ReadInt32BigEndian(rest[1..]);
            if (rest.Length < length)
            {
                break;
            }

            joined.Write(rest[..length]);
            if (rest[0] == 'Z')
            {
                joined.Write(Notice());
                ended++;
            }

            rest = rest[length..];
        }

        joined.Write(rest);
        return ended < answers ? null : joined.ToArray();
    }

    private byte[] Notice()
    {
        var fields = Encoding.UTF8.GetBytes($"SNOTICE\0VNOTICE\0C00000\0M{notice}\0\0");
        var message = new byte[HeadBytes + fields.Length];
        message[0] = (byte)'N';
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(1), message.Length - 1);
        fields.CopyTo(message, HeadBytes);
        return message;
    }
}
