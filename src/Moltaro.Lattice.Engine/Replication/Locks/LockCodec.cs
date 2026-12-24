using System.Buffers.Binary;
using System.Text;

namespace Moltaro.Lattice.Replication.Locks;

// The ID is local to one lock connection. An acquire adds a mode, ticks,
// a UInt16 byte count and strict UTF-8. Only a grant carries a position.
internal static class LockCodec
{
    private const int Header = 1 + sizeof(ulong);
    private const int Acquisition = Header + 1 + sizeof(long) + sizeof(ushort);
    private const int MaxNameBytes = Protocol.MaxDataPayload - Acquisition;
    public const int MaxReplyBytes = Header + 2 * sizeof(ulong);

    public static void AddRequest(FrameConnection connection, in LockRequest request)
    {
        var length = request.Name is null ? Header : Acquisition + Protocol.StrictUtf8.GetByteCount(request.Name);
        var frame = connection.OpenFrame(FrameKindEnum.LockRequest, 0, 0, length);
        Write(frame[Protocol.HeaderSize..], request);
        connection.SealFrame(frame);
    }

    public static void AddReply(FrameConnection connection, in LockReply reply)
    {
        Span<byte> payload = stackalloc byte[MaxReplyBytes];
        var length = Write(payload, reply);
        connection.Add(FrameKindEnum.LockReply, 0, payload[..length]);
    }

    public static int Validate(string name, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!ValidTimeout(timeout))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The contention timeout must be between zero and one day.");
        }

        // Check the UTF-16 length first. An oversized input need not fit even
        // the Int32 byte count returned by the encoder.
        if (name.Length <= MaxNameBytes)
        {
            try
            {
                var count = Protocol.StrictUtf8.GetByteCount(name);
                if (count <= MaxNameBytes)
                {
                    return count;
                }
            }
            catch (EncoderFallbackException error)
            {
                throw new ArgumentException("The lock name must be well-formed Unicode.", nameof(name), error);
            }
        }

        throw new ArgumentException($"A lock name may contain at most {MaxNameBytes} UTF-8 bytes.", nameof(name));
    }

    private static bool ValidTimeout(TimeSpan timeout) =>
        timeout == TimeSpan.Zero || LatticeDatabaseOptions.IsFiniteTimeout(timeout);

    public static int Write(Span<byte> destination, in LockRequest request)
    {
        WriteHeader(destination, (byte)request.Kind, request.Id);
        if (request.Kind is LockRequestKindEnum.Cancel or LockRequestKindEnum.Release)
        {
            return Header;
        }

        if (request.Kind != LockRequestKindEnum.Acquire || !Enum.IsDefined(request.Mode))
        {
            throw Invalid();
        }

        var count = Validate(request.Name!, request.Timeout);
        destination[Header] = (byte)request.Mode;
        BinaryPrimitives.WriteInt64LittleEndian(destination[(Header + 1)..], request.Timeout.Ticks);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[(Acquisition - 2)..], checked((ushort)count));
        Protocol.StrictUtf8.GetBytes(request.Name, destination[Acquisition..]);
        return Acquisition + count;
    }

    public static int Write(Span<byte> destination, in LockReply reply)
    {
        if (!Enum.IsDefined(reply.Kind) || (reply.Kind == LockReplyKindEnum.Granted) != reply.Position.IsValid)
        {
            throw Invalid();
        }

        WriteHeader(destination, (byte)reply.Kind, reply.Id);
        if (reply.Kind != LockReplyKindEnum.Granted)
        {
            return Header;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination[Header..], reply.Position.History);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[(Header + sizeof(ulong))..], reply.Position.Sequence);
        return MaxReplyBytes;
    }

    public static LockRequest ReadRequest(ReadOnlySpan<byte> payload)
    {
        var id = ReadId(payload);
        var kind = (LockRequestKindEnum)payload[0];
        if (kind is LockRequestKindEnum.Cancel or LockRequestKindEnum.Release && payload.Length == Header)
        {
            return new LockRequest(kind, id);
        }

        if (kind != LockRequestKindEnum.Acquire || payload.Length <= Acquisition ||
            payload.Length > Protocol.MaxDataPayload ||
            BinaryPrimitives.ReadUInt16LittleEndian(payload[(Acquisition - 2)..]) != payload.Length - Acquisition)
        {
            throw Invalid();
        }

        var mode = (LatticeLockModeEnum)payload[Header];
        var timeout = TimeSpan.FromTicks(BinaryPrimitives.ReadInt64LittleEndian(payload[(Header + 1)..]));
        if (!Enum.IsDefined(mode) || !ValidTimeout(timeout))
        {
            throw Invalid();
        }

        string name;
        try
        {
            name = Protocol.StrictUtf8.GetString(payload[Acquisition..]);
        }
        catch (DecoderFallbackException)
        {
            throw Invalid();
        }

        return string.IsNullOrWhiteSpace(name) ? throw Invalid() : new LockRequest(kind, id, name, mode, timeout);
    }

    // The position of a grant travels without its leadership, which the line of the child names.
    public static LockReply ReadReply(ReadOnlySpan<byte> payload, LeadershipLine leaderships)
    {
        var id = ReadId(payload);
        var kind = (LockReplyKindEnum)payload[0];
        if (kind != LockReplyKindEnum.Granted)
        {
            return Enum.IsDefined(kind) && payload.Length == Header ? new LockReply(kind, id) : throw Invalid();
        }

        if (payload.Length != MaxReplyBytes)
        {
            throw Invalid();
        }

        var history = BinaryPrimitives.ReadUInt64LittleEndian(payload[Header..]);
        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(payload[(Header + sizeof(ulong))..]);
        return history == 0 ? throw Invalid() : new LockReply(kind, id, leaderships.PositionOf(history, sequence));
    }

    private static void WriteHeader(Span<byte> destination, byte kind, ulong id)
    {
        destination[0] = kind;
        BinaryPrimitives.WriteUInt64LittleEndian(destination[1..], id == 0 ? throw Invalid() : id);
    }

    private static ulong ReadId(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < Header)
        {
            throw Invalid();
        }

        var id = BinaryPrimitives.ReadUInt64LittleEndian(payload[1..]);
        return id == 0 ? throw Invalid() : id;
    }

    private static LatticeException Invalid() => Protocol.Invalid("The lock message is invalid.");
}
