namespace Moltaro.Lattice.Engine.Delivery;

// A block of the shared tail under the lock of the writes. The sender copies
// directly into a frame before leaving the lock. A reused block starts empty
// and keeps no link to its former successor.
internal sealed class DeliveryBlock(int capacity)
{
    public byte[] Bytes { get; } = GC.AllocateUninitializedArray<byte>(capacity);

    public int Used { get; set; }

    public DeliveryBlock? Next { get; set; }

    public void Reset()
    {
        Used = 0;
        Next = null;
    }
}
