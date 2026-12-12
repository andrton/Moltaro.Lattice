using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.TestSupport.Memory;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// Under Writes, size every distinct block and both kinds of bookkeeping independently
// of their counters. Pending bytes exclude the transaction being encoded.
internal static class DeliveryInventory
{
    public const int Block = 1_048_576;
    private const int Page = 256;

    public static DeliveryBlock[] Blocks(DeliveryTail tail)
    {
        var observed = new HashSet<DeliveryBlock>(ReferenceEqualityComparer.Instance);
        TakeChain(tail.FirstBlock);
        TakeChain(tail.TakenBlock);
        TakeChain(tail.SpareBlock);
        return [.. observed];

        void TakeChain(DeliveryBlock? block)
        {
            while (block is not null && observed.Add(block))
            {
                block = block.Next;
            }
        }
    }

    public static void Check(DeliveryTail tail, long writing = 0)
    {
        var blocks = Blocks(tail);
        var metadata = tail.MetadataArrays().ToArray();
        Assert.Distinct(metadata);
        Assert.All(blocks, block => Assert.Equal(Block, block.Bytes.Length));
        Assert.Equal(blocks.Length * RuntimeLayout.ArrayBytes(typeof(byte), Block), tail.CapacityBytes);
        Assert.Equal(metadata.Sum(Bytes), tail.MetadataCapacityBytes);

        if (!tail.Retains)
        {
            Assert.Empty(blocks);
            Assert.Empty(metadata);
            Assert.Equal(0, tail.PendingBytes);
            return;
        }

        // A final UTF-8 scalar can leave three bytes unused. Pair half-filled blocks
        // and allow the first and last blocks and one spare.
        var payload = tail.PendingBytes + writing;
        var pairs = (payload + Block - 4) / (Block - 3);
        Assert.True(blocks.Length <= 2 * pairs + 3);
        if (tail.PendingBytes > 0)
        {
            Assert.NotEmpty(metadata);
        }
    }

    // One 16-byte pair per transaction in pages, plus decreasing maxima in a ring.
    // Even taking lengths 1, 2, ..., k, the k smaller maxima require k(k+1)/2 bytes.
    // Round capacity up by doubling. Growth can briefly hold the old half-sized ring.
    public static long MetadataBound(long limit, int records, bool growing)
    {
        var pages = records == 0 ? 1 : (records + Page - 1) / Page + 1;
        var candidates = 1 + (int)((Math.Sqrt(1 + 8.0 * limit) - 1) / 2);
        var capacity = 4;
        while (capacity < candidates)
        {
            capacity *= 2;
        }

        var bytes = pages * Pairs(Page) + Pairs(capacity);
        return growing ? bytes + Pairs(capacity / 2) : bytes;

        static long Pairs(int count) => RuntimeLayout.ArrayHeaderBytes + count * 16L;
    }

    public static long Bytes(Array array)
    {
        var element = array.GetType().GetElementType()!;
        return RuntimeLayout.ArrayBytes(element, array.Length);
    }
}
