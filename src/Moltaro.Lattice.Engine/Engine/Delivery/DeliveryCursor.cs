namespace Moltaro.Lattice.Engine.Delivery;

// One claim on the shared tail, protected by the lock of the writes. The sender
// owns no separate reference to a block. Clearing Block revokes access immediately,
// even if the connection is still waiting for the network.
internal sealed class DeliveryCursor(DeliveryBlock start, int offset, ulong position, Action? reset)
{
    public DeliveryBlock? Block { get; set; } = start;

    public int Offset { get; set; } = offset;

    public ulong Acknowledged { get; set; } = position;

    public bool Capturing { get; set; } = true;

    // Set only when the complete transaction is in the connection's frame buffer.
    public ulong Sent { get; set; } = position;

    // A standalone reader has no connection to reset. Always called outside the lock.
    public Action? Reset { get; } = reset;

    public DeliveryCursor? NextReset { get; set; }
}
