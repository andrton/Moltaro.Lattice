namespace Moltaro.Lattice.Engine.Writes;

// A short run of prepared writes that share one commit of the persistence step. A batch is never split
// across two: it is published whole, at one position.
//
// A group is formed from the writes that are prepared when the persistence step becomes free: at most
// MaxOperations writes or MaxEncodedSize bytes of PreparedWrite.EncodedSize. A write larger than
// MaxEncodedSize forms a group alone, so the size of a group bounds what accumulates and never refuses a
// write. The commit stage never waits for a group to fill.
//
// Successful writes take consecutive positions in the order of Writes. A durable semantic
// refusal settles its receipt in the same commit without taking a position.
//
// WriteCoordinator reuses the group only after settlement. MemoryOnly hands it directly
// to IPersistence. Durable encodes the decisions and lends those bytes to the session.
internal sealed class CommitGroup
{
    public const int MaxOperations = 32;

    public const long MaxEncodedSize = 8L * 1024 * 1024;

    private readonly List<PreparedWrite> _writes = new(MaxOperations);

    public IReadOnlyList<PreparedWrite> Writes => _writes;

    // The sum of PreparedWrite.EncodedSize of the writes of the group.
    public long EncodedSize { get; private set; }

    // Takes the write into the group when it fits: when the group is empty, or holds fewer than
    // MaxOperations writes and the bytes of the write keep it within MaxEncodedSize. False otherwise,
    // and the group is as it was.
    public bool TryAdd(PreparedWrite write)
    {
        if (_writes.Count > 0 && (_writes.Count == MaxOperations || EncodedSize + write.EncodedSize > MaxEncodedSize))
        {
            return false;
        }

        _writes.Add(write);
        EncodedSize += write.EncodedSize;

        return true;
    }

    // A prepared write may still be withdrawn until the effects handoff.
    public void RemoveAt(int index)
    {
        EncodedSize -= _writes[index].EncodedSize;
        _writes.RemoveAt(index);
    }

    // Empties the group for the next commit.
    public void Clear()
    {
        _writes.Clear();
        EncodedSize = 0;
    }
}
