using System.Buffers.Binary;
using Moltaro.Lattice.Replication.Transactions;

namespace Moltaro.Lattice.Engine.Delivery;

// Reads one child's cursor under the lock of the writes. A span from Take lives
// only until the connection copies it into its own frame in the same hold.
// Revocation clears the cursor even while the sender is suspended.
internal sealed class DeliveryReader(DeliveryCursor cursor)
{
    public DeliveryBlock Block => cursor.Block ?? throw new IOException("The delivery cursor was removed.");

    public bool HasBytes()
    {
        var block = Block;
        if (cursor.Offset == block.Used && block.Next is { } next)
        {
            cursor.Block = next;
            cursor.Offset = 0;
            block = next;
        }

        return cursor.Offset < block.Used;
    }

    // The encoder always puts the entire header in one block.
    public (ulong Sequence, long Length) Transaction()
    {
        var header = Block.Bytes.AsSpan(cursor.Offset);
        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(header);
        var effects = (long)BinaryPrimitives.ReadUInt64LittleEndian(header[sizeof(ulong)..]);

        return (sequence, TransactionFormat.HeaderSize + effects);
    }

    public ReadOnlySpan<byte> Take(long most)
    {
        var block = Block;
        var count = (int)Math.Min(most, block.Used - cursor.Offset);
        var bytes = block.Bytes.AsSpan(cursor.Offset, count);
        cursor.Offset += count;

        return bytes;
    }
}
