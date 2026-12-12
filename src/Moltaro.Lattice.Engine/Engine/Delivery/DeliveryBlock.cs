namespace Moltaro.Lattice.Engine.Delivery;

// The publishing thread writes the bytes, then publishes Used and finally
// Next. The sender follows only complete transactions (DeliveryTail), with
// acquire reads of the end and link. A block can be reused only after every
// cursor has passed it or been detached under its own lock.
internal sealed class DeliveryBlock(int capacity)
{
    public byte[] Bytes { get; } = GC.AllocateUninitializedArray<byte>(capacity);

    private int _used;
    private DeliveryBlock? _next;

    public int Used
    {
        get => Volatile.Read(ref _used);
        set => Volatile.Write(ref _used, value);
    }

    public DeliveryBlock? Next
    {
        get => Volatile.Read(ref _next);
        set => Volatile.Write(ref _next, value);
    }

    public void Reset()
    {
        Used = 0;
        Next = null;
    }
}
