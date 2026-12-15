using System.Buffers.Binary;
using System.Text;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.TestSupport.Concurrency.AdvisoryLocks;

namespace Moltaro.Lattice.Engine.Tests.Replication.Locks;

public sealed class LockCodecTests
{
    // One kind, an acquisition ID, one mode, the ticks and a UInt16 byte count.
    internal const int NameBytes = Protocol.MaxDataPayload - 20;

    [Fact(Skip = Planned)]
    public void One_acquisition_preserves_the_full_id_mode_ticks_and_exact_UTF8_spelling()
    {
        const string name = "e\u0301É🙂 ";
        var request = new LockRequest(LockRequestKindEnum.Acquire, 0x0807060504030201, name,
            LatticeLockModeEnum.Exclusive, TimeSpan.FromTicks(0x04030201));

        var encoded = Encode(request);
        Assert.Equal(Convert.FromHexString("0101020304050607080101020304000000000A00"), encoded[..20]);
        Assert.Equal(Encoding.UTF8.GetBytes(name), encoded[20..]);
        Assert.Equal(request, LockCodec.ReadRequest(encoded));
    }

    [Fact(Skip = Planned)]
    public void Only_the_grant_carries_a_published_position()
    {
        var release = new LockRequest(LockRequestKindEnum.Release, ulong.MaxValue);
        Check(release, "03FFFFFFFFFFFFFFFF");
        Check(new LockRequest(LockRequestKindEnum.Cancel, 1), "020100000000000000");

        var position = new LatticePosition(0x0807060504030201, 0x8877665544332211);
        Check(new LockReply(LockReplyKindEnum.Granted, 2, position),
            "01020000000000000001020304050607081122334455667788");
        Check(new LockReply(LockReplyKindEnum.Granted, 1, new LatticePosition(1, 0)),
            "01010000000000000001000000000000000000000000000000");
        Check(new LockReply(LockReplyKindEnum.Busy, 3), "020300000000000000");
        Check(new LockReply(LockReplyKindEnum.Retired, 4), "030400000000000000");
        Check(new LockReply(LockReplyKindEnum.Unavailable, 5), "040500000000000000");
    }

    [Theory(Skip = Planned)]
    [InlineData(false)]
    [InlineData(true)]
    public void One_payload_allows_the_exact_byte_limit_and_never_truncates_a_name(bool supplementary)
    {
        foreach (var size in new[] { NameBytes - 1, NameBytes })
        {
            var name = Name(size, supplementary);
            var request = new LockRequest(LockRequestKindEnum.Acquire, ulong.MaxValue, name,
                LatticeLockModeEnum.Shared, TimeSpan.FromDays(1));
            var encoded = Encode(request);
            Assert.Equal(20 + size, encoded.Length);
            Assert.Equal(request, LockCodec.ReadRequest(encoded));
        }

        var tooLong = new LockRequest(LockRequestKindEnum.Acquire, 1, Name(NameBytes + 1, supplementary));
        Assert.Throws<ArgumentException>(() => Encode(tooLong));
        var overflow = Encode(tooLong with { Name = Name(NameBytes, supplementary) });
        BinaryPrimitives.WriteUInt16LittleEndian(overflow.AsSpan(18), NameBytes + 1);
        InvalidRequest([.. overflow, 0x61]);
    }

    [Fact(Skip = Planned)]
    public void An_acquisition_rejects_bad_fields_invalid_text_and_inconsistent_lengths()
    {
        var valid = Encode(new LockRequest(LockRequestKindEnum.Acquire, 1, "key"));
        Assert.Equal(TimeSpan.Zero, LockCodec.ReadRequest(valid).Timeout);
        CheckSize(valid, InvalidRequest);
        InvalidRequest([0xff, .. valid[1..]]);
        InvalidRequest([.. valid[..1], .. new byte[8], .. valid[9..]]);
        InvalidRequest([.. valid[..9], 2, .. valid[10..]]);
        InvalidRequest([.. valid[..18], 0, 0]);
        InvalidRequest([.. valid[..20], 32, 32, 32]);
        InvalidRequest([.. valid[..20], 0xed, 0xa0, 0x80]);
        InvalidRequest([.. valid[..20], 0xc0, 0x80, 0x21]);
        InvalidRequest([.. valid[..20], 0x61, 0xe2, 0x82]);
        InvalidRequest([.. valid[..18], 0xff, 0xff, .. valid[20..]]);

        foreach (var ticks in new[] { -1, TimeSpan.FromDays(1).Ticks + 1, long.MaxValue, long.MinValue })
        {
            BinaryPrimitives.WriteInt64LittleEndian(valid.AsSpan(10), ticks);
            InvalidRequest(valid);
        }
    }

    [Fact(Skip = Planned)]
    public void A_reply_requires_a_known_kind_a_valid_id_and_a_real_history_on_a_grant()
    {
        InvalidReply(Convert.FromHexString("FF0100000000000000"));
        InvalidReply(Convert.FromHexString("01010000000000000000000000000000000100000000000000"));
        InvalidReply(Convert.FromHexString("01000000000000000001000000000000000100000000000000"));
        InvalidRequest(Convert.FromHexString("FF0100000000000000"));
    }

    internal static string Name(int bytes, bool supplementary)
    {
        var prefix = supplementary ? string.Concat(Enumerable.Repeat("🙂", bytes / 4)) : "";
        return prefix + new string('a', bytes - Encoding.UTF8.GetByteCount(prefix));
    }

    private static byte[] Encode(LockRequest request)
    {
        var bytes = new byte[Protocol.MaxDataPayload];
        var length = LockCodec.Write(bytes, request);
        return bytes[..length];
    }

    private static void Check(LockRequest request, string hex)
    {
        var bytes = Encode(request);
        Assert.Equal(Convert.FromHexString(hex), bytes);
        Assert.Equal(request, LockCodec.ReadRequest(bytes));
        CheckSize(bytes, InvalidRequest);
        InvalidRequest([bytes[0], .. new byte[8]]);
    }

    private static void Check(LockReply reply, string hex)
    {
        var bytes = new byte[hex.Length / 2];
        Assert.Equal(bytes.Length, LockCodec.Write(bytes, reply));
        Assert.Equal(Convert.FromHexString(hex), bytes);
        Assert.Equal(reply, LockCodec.ReadReply(bytes));
        CheckSize(bytes, InvalidReply);
        InvalidReply([bytes[0], .. new byte[8], .. bytes[9..]]);
    }

    private static void CheckSize(byte[] bytes, Action<byte[]> invalid)
    {
        for (var length = 0; length < bytes.Length; length++)
        {
            invalid(bytes[..length]);
        }

        invalid([.. bytes, 0]);
    }

    private static void InvalidRequest(byte[] bytes) =>
        Assert.Equal(LatticeErrorEnum.ValidationFailed,
            Assert.Throws<LatticeException>(() => LockCodec.ReadRequest(bytes)).Error);

    private static void InvalidReply(byte[] bytes) =>
        Assert.Equal(LatticeErrorEnum.ValidationFailed,
            Assert.Throws<LatticeException>(() => LockCodec.ReadReply(bytes)).Error);
}
