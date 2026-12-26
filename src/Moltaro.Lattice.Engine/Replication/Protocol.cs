using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Replication;

// The fixed numbers of the replication transport between a master and its children
// (docs/design/milestone-1-engine-contract.md, "Replication transport and initial loading"). They are
// rules of the format, the same on every node, not settings: a node that differs in one of them is
// another format and is refused in the handshake.
//
// A frame is a header of HeaderSize bytes and a body of BodyLength bytes. The body is the payload and,
// in its last CheckSize bytes, the check: the CRC32C of the header and of the payload (FrameCheck). The
// header, the check and the bodies of the handshake are little-endian on every machine; only the bytes
// of a root travel in the byte order of the sender, which LayoutFormat announces (Replication.Load).
internal static class Protocol
{
    // The first four bytes of every frame, "LATT" in little-endian order.
    public const uint Magic = 0x5454414C;

    // The version of the frame: its header, its check and the meaning of its kinds.
    public const ushort Version = 8;

    // The bytes of the header of a frame (FrameHeader).
    public const int HeaderSize = 32;

    // The bytes of the check at the end of every body.
    public const int CheckSize = 4;

    // The largest body of a data frame, Schema, Blocks or Transaction, its check included.
    public const int MaxDataBody = 64 * 1024;

    // The largest payload of a data frame.
    public const int MaxDataPayload = MaxDataBody - CheckSize;

    // The largest frame: a header and the largest body.
    public const int MaxFrame = HeaderSize + MaxDataBody;

    // Bit 0 of FrameHeader.Flags: the frame is the last one of a root, or of the schema, or of the
    // whole roots it holds, or of a transaction, or of a forwarded write or its reply. No other flag is
    // defined.
    public const uint EndsABody = 1;

    // The payload of Hello (FrameCodec.WriteHelloBody): a Guid (16), the history (8), the fingerprint of the schema (32),
    // five Int32 (20), the number of the instance (16), the leadership (8) and the sequence (8) of what it applied last,
    // and the field of the database name (NameField). That of HelloReply goes on with the leaderships of the master.
    public const int HelloPayloadSize = 108 + NameField.Size;

    // One leadership in a HelloReply: its number and its start, 8 bytes each.
    public const int LeadershipSize = 16;

    // The payload of Refuse: its reason as a UInt16.
    public const int RefusePayloadSize = 2;

    // The payload of LoadEnd: the capture start S, the readiness position R and the number of
    // roots sent, then the current operation generation (Load.LoadEndBody).
    public const int LoadEndPayloadSize = 32;

    // The payload of Applied: the sequence up to which the child has applied all it received, a UInt64.
    public const int AppliedPayloadSize = sizeof(ulong);

    // An Applied frame and the largest frame: what a child's sender adds before one send, an Applied and
    // then a frame of a forwarded write (Engine.Child.Forwarding.ChildSender). The buffer of the frames a
    // connection sends holds this much (FrameConnection).
    public const int AppliedAndMaxFrame = HeaderSize + AppliedPayloadSize + CheckSize + MaxFrame;

    // The format of what the bodies of a load and of the stream hold: the envelope of a root, the
    // framing of roots and of the schema, the body of LoadEnd (Replication.Load), the transactions and
    // their effects (Replication.Transactions), and the writes a child forwards with their replies
    // (Replication.Forwarding). 11 lets a child come back: it says what it has applied, and its stream can go on from
    // there without a load. 10 drops the minimum position of a forwarded write, so a status lookup has
    // a kind of its own, and a write may expect an Int64 version instead of a revision. 9 adds operation IDs,
    // status, replay, generations and supplied numeric types.
    // 8 carries ordered composite keys
    // and references and the schema with open enums. 7 adds partial update commands,
    // sparse committed effects and correlated command outcomes. 6 carries Map and Set entries in the
    // root body and rebuilds their lookups on receipt. 5 adds to 4 the number of the member of a
    // write batch in the envelope of a root and the write batch a child forwards; 4 adds to 3 the identity of the unique index a refusal of a
    // forwarded write names; 3 adds to 2 the writes a child forwards on the connection, with their replies;
    // 2 is the format whose LoadEnd carries S and R and whose stream follows the load.
    public const int WireFormat = 11;

    // The bit of LayoutFormat that a node whose numbers are big-endian sets.
    public const int BigEndianLayout = 0x0001_0000;

    // Decodes received UTF-8 and refuses what is not well-formed, rather than replacing it.
    public static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // A supplementary character needs four bytes. Requesting at least that much
    // room lets every iteration finish at a character boundary and make progress.
    public static void WriteUtf8(IBufferWriter<byte> output, ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            Utf8.FromUtf16(text, output.GetSpan(4), out var read, out var written);
            output.Advance(written);
            text = text[read..];
        }
    }

    // The format of the bytes of a root as the sender stores them: the layout version
    // (Storage.Roots.RootLayout.Version) in the low 16 bits, and BigEndianLayout when the machine stores
    // numbers big-endian. A root travels as the bytes of the arena, so a node of another layout version
    // or of the other byte order has another layout format and is refused with Format; no conversion is
    // built.
    public static int LayoutFormat => BitConverter.IsLittleEndian ? (int)RootLayout.Version : (int)RootLayout.Version | BigEndianLayout;

    // The largest body of a frame of the kind, its check included; 0 for a value that is no kind. A
    // frame whose header announces more is refused from the header alone, before its body is read.
    public static int MaxBodyOf(FrameKindEnum kind) => kind switch
    {
        FrameKindEnum.Hello => HelloPayloadSize + CheckSize,
        FrameKindEnum.HelloReply => HelloPayloadSize + LeadershipLine.Longest * LeadershipSize + CheckSize,
        FrameKindEnum.Schema or FrameKindEnum.Blocks or FrameKindEnum.Transaction or FrameKindEnum.WriteRequest or FrameKindEnum.WriteReply => MaxDataBody,
        FrameKindEnum.LoadEnd => LoadEndPayloadSize + CheckSize,
        FrameKindEnum.Refuse => RefusePayloadSize + CheckSize,
        FrameKindEnum.Generation => sizeof(long) + CheckSize,
        FrameKindEnum.LockRequest => MaxDataBody,
        FrameKindEnum.LockReply => Locks.LockCodec.MaxReplyBytes + CheckSize,
        FrameKindEnum.Applied => AppliedPayloadSize + CheckSize,
        FrameKindEnum.Closed or FrameKindEnum.Heartbeat or FrameKindEnum.Waiting => CheckSize,
        _ => 0,
    };

    // The refusal of what a peer sent that breaks a rule of the format: ValidationFailed with the reason.
    public static LatticeException Invalid(string message) => new(LatticeErrorEnum.ValidationFailed, message);
}
