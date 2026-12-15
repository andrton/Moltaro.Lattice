namespace Moltaro.Lattice.Replication.Locks;

internal static class LockCodec
{
    public static int Write(Span<byte> destination, in LockRequest request) =>
        throw new NotSupportedException();

    public static int Write(Span<byte> destination, in LockReply reply) =>
        throw new NotSupportedException();

    public static LockRequest ReadRequest(ReadOnlySpan<byte> payload) =>
        throw new NotSupportedException();

    public static LockReply ReadReply(ReadOnlySpan<byte> payload) =>
        throw new NotSupportedException();
}
