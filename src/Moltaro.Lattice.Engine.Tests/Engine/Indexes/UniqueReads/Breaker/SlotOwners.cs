namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.Breaker;

// Who has each of the slots at every sequence from the first one on. The one writer writes it down before it submits the write
// of that sequence, so a read is judged by the positions its node was at before and after it, and by nothing else.
internal sealed class SlotOwners(IReadOnlyList<long> slots, long first, int sequences)
{
    private readonly SlotOwner[] _owners = new SlotOwner[(long)sequences * slots.Count];

    public IReadOnlyList<long> Slots => slots;

    public void WriteDown(long sequence, ReadOnlySpan<SlotOwner> owners) => owners.CopyTo(_owners.AsSpan((int)(sequence - first) * slots.Count));

    public SlotOwner At(int slot, long sequence) => _owners[((sequence - first) * slots.Count) + slot];

    // Whether the answer was true at one of the positions from the one before the read to the one after it.
    public bool Had(int slot, SlotOwner answer, long before, long after)
    {
        for (var sequence = before; sequence <= after; sequence++)
        {
            if (At(slot, sequence) == answer)
            {
                return true;
            }
        }

        return false;
    }

    // The owners about those positions, the ones that follow each other without a change once.
    public string Describe(int slot, long before, long after)
    {
        var last = first + sequences - 1;
        var told = new List<string>();
        SlotOwner? previous = null;

        for (var sequence = Math.Max(first, before - 3); sequence <= Math.Min(last, after + 3) && told.Count < 40; sequence++)
        {
            var owner = At(slot, sequence);

            if (owner != previous)
            {
                told.Add($"{owner} at {sequence}");
                previous = owner;
            }
        }

        return string.Join(", ", told);
    }
}
