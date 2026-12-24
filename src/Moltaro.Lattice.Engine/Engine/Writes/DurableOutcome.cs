using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Forwarding;

namespace Moltaro.Lattice.Engine.Writes;

// A retained decision has no copy of the input or position. Success stores
// Changed, a command count and its bitmap. Rejection stores the stable error,
// member number and optional UTF-8 index name. The provider owns the sequence.
internal static class DurableOutcome
{
    private const byte Version = 1;
    private const int Header = 7;
    private const int Digest = SHA256.HashSizeInBytes;
    private static readonly UTF8Encoding Text = new(false, true);

    public static ReadOnlyMemory<byte> Encode(OperationAnswer answer)
    {
        var length = answer.IndexName is { } name ? Text.GetByteCount(name) : answer.Updates.Bits?.Length ?? 0;
        var bytes = new byte[checked(Header + length + Digest)];
        bytes[0] = Version;
        bytes[1] = checked((byte)answer.Error);
        bytes[2] = answer.Result.Changed ? (byte)1 : (byte)0;
        var number = answer.Error == default ? answer.Updates.Count : answer.Member ?? -1;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(3), number);
        if (answer.IndexName is { } index)
        {
            Text.GetBytes(index, bytes.AsSpan(Header));
        }
        else
        {
            answer.Updates.Bits?.CopyTo(bytes, Header);
        }

        SHA256.HashData(bytes.AsSpan(..^Digest), bytes.AsSpan(^Digest..));
        return bytes;
    }

    // The receipt keeps the sequence of the write and not its leadership, which the line of the master names; a write whose
    // leadership the line no longer holds has the position of leadership 0.
    public static OperationAnswer Decode(LatticePersistenceReceipt receipt, LeadershipLine leaderships)
    {
        var bytes = receipt.Outcome.Span;
        if (bytes.Length < Header + Digest || bytes[0] != Version || bytes[2] > 1 ||
            !bytes[^Digest..].SequenceEqual(SHA256.HashData(bytes[..^Digest])))
        {
            throw Damaged();
        }

        var error = (LatticeErrorEnum)bytes[1];
        var number = BinaryPrimitives.ReadInt32LittleEndian(bytes[3..]);
        var payload = bytes[Header..^Digest];
        var id = receipt.Admission.OperationId;
        if (receipt.State == LatticeOperationStateEnum.Committed)
        {
            if (receipt.Sequence is not > 0 || error != default || number < 0 ||
                payload.Length != UpdateOutcome.BitmapLength(number) ||
                bytes[2] == 0 && payload.ContainsAnyExcept((byte)0))
            {
                throw Damaged();
            }

            var position = leaderships.PositionOf(id.History, receipt.Sequence.Value);
            var result = new LatticeWriteResult(position, bytes[2] != 0).WithOperation(id);
            var updates = number == 0 ? default : new UpdateBitmap(number, payload.ToArray());
            return new OperationAnswer(result, updates, default, null, null);
        }

        if (receipt.State != LatticeOperationStateEnum.Rejected || receipt.Sequence.HasValue || bytes[2] != 0 ||
            !LatticeOperationStatus.IsTerminalRejection(error) || number < -1 ||
            (error == LatticeErrorEnum.UniqueConstraintViolation) != !payload.IsEmpty)
        {
            throw Damaged();
        }

        try
        {
            var name = payload.IsEmpty ? null : Text.GetString(payload);
            return new OperationAnswer(default(LatticeWriteResult).WithOperation(id), default,
                error, number < 0 ? null : number, name);
        }
        catch (DecoderFallbackException)
        {
            throw Damaged();
        }
    }

    private static LatticeException Damaged() =>
        new(LatticeErrorEnum.Unavailable, "The retained operation result is damaged.");
}
