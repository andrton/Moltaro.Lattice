namespace Moltaro.Lattice.Engine.Delivery;

// A page of pending transaction lengths and monotonic publication timestamps.
// DeliveryHistory owns its chain under the lock of the writes. A 4 KiB payload
// bounds the unused entries at either end without copying during growth.
internal sealed class DeliveryPage
{
    public const int Size = 256;

    public readonly (long Length, long Timestamp)[] Entries = new (long, long)[Size];

    public DeliveryPage? Next;
}
