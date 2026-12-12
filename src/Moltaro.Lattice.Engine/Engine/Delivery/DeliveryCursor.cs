namespace Moltaro.Lattice.Engine.Delivery;

// The writes lock protects the claim and acknowledgements. The sender takes
// only Gate for its position and one copy into a frame. Revocation and moving
// past a released block take the writes lock first, then Gate. Clearing Block
// revokes access even when the sender is suspended. Sent publishes the last
// complete transaction to the receiver validating Applied.
internal sealed class DeliveryCursor(DeliveryBlock start, int offset, ulong position, Action? reset)
{
    private DeliveryBlock? _block = start;
    private ulong _sent = position;

    public Lock Gate { get; } = new();

    // The writes lock alone suffices to check registration. Only removal
    // under both locks sets this to null.
    public DeliveryBlock? Block
    {
        get => Volatile.Read(ref _block);
        set => Volatile.Write(ref _block, value);
    }

    public int Offset { get; set; } = offset;

    public ulong Acknowledged { get; set; } = position;

    public bool Capturing { get; set; } = true;

    // Set only when the complete transaction is in the connection's frame buffer.
    public ulong Sent
    {
        get => Volatile.Read(ref _sent);
        set => Volatile.Write(ref _sent, value);
    }

    // A standalone reader has no connection to reset. Always called outside the lock.
    public Action? Reset { get; } = reset;

    public DeliveryCursor? NextReset { get; set; }
}
