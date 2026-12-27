namespace Moltaro.Lattice.Engine.Delivery;

// One child's place in the tail. The writes lock protects the claim and
// acknowledgements. The sender takes only Gate for its position and one copy into a
// frame. Revocation and moving past a released block take the writes lock first,
// then Gate. Clearing Block revokes access even when the sender is suspended. A
// child that lost its connection leaves its cursor as a claim (DeliveryTail.Leave).
internal sealed class DeliveryCursor(DeliveryBlock start, int offset, ulong position, Action? reset)
{
    private DeliveryBlock? _block = start;
    private ulong _sent = position;

    public Lock Gate { get; } = new();

    // Null once no connection reads from the cursor: it was removed, or it is a claim. Set to null
    // under both locks, so the writes lock alone suffices to check it.
    public DeliveryBlock? Block
    {
        get => Volatile.Read(ref _block);
        set => Volatile.Write(ref _block, value);
    }

    public int Offset { get; set; } = offset;

    public ulong Acknowledged { get; set; } = position;

    public bool Capturing { get; set; } = true;

    // The child was given the whole database and has not said yet that it is Ready with it. No age counts against it, since
    // it can confirm nothing.
    public bool Loading { get; set; }

    // Since when the master does not read what the child sends, null while it does.
    public long? UnreadSince { get; set; }

    // Since when the cursor is the claim of a child without a connection; null while it has one.
    public long? LostAt { get; set; }

    // The number of the instance whose claim it is.
    public Guid Instance { get; set; }

    // The age of a change this child has not confirmed counts from here at the earliest: moved on by the time in which
    // the master did not read it. A later change is never older than an earlier one, so it holds for every one after it.
    public long CountsFrom { get; set; } = long.MinValue;

    // Set only when the complete transaction is in the connection's frame buffer, and read by
    // the receiver that validates Applied.
    public ulong Sent
    {
        get => Volatile.Read(ref _sent);
        set => Volatile.Write(ref _sent, value);
    }

    // A standalone reader and a claim have no connection to reset. Always called outside the lock.
    public Action? Reset { get; set; } = reset;

    public DeliveryCursor? NextReset { get; set; }
}
