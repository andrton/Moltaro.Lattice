namespace ApplicationTables;

// Where the time of one operation went, over all of its attempts.
internal sealed class OperationTimes
{
    // Until the lock was granted and the memory of the node had caught up.
    public TimeSpan Lock { get; set; }

    // The calculation and the transaction.
    public TimeSpan Save { get; set; }

    // From the commit until this node saw the change.
    public TimeSpan Visible { get; set; }

    public TimeSpan Total => Lock + Save + Visible;
}
