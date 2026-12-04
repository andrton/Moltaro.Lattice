using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Text;

namespace Moltaro.Lattice.Engine.Tests.Engine.Text;

// One entry of the text table as the tests observe it, from what the table shows them: the address the
// locator maps its ID to, its place among the writer entries, the bucket set, bucket and depth of the
// chain that links it, and its count of references.
internal readonly record struct TextEntry(
    uint Id, ArenaAddress Address, int WriterOrdinal, TextBucketSetEnum BucketSet, int Bucket, int BucketDepth, long References)
{
    // Under the lock of the writes: null when the locator maps the ID to no entry.
    public static TextEntry? Of(TextTable texts, uint id)
    {
        var ordinal = texts.Locator.Ordinal(id);
        if (ordinal < 0)
        {
            return null;
        }

        var slots = texts.WriterSlots;
        var reference = (uint)ordinal + 1;
        var slot = slots.At(reference);
        Assert.Equal(id, slot.Id);
        var address = texts.AddressOf(id);

        // The head of the chain is the entry with no previous one; the set whose bucket for the hash
        // starts with that head is the set that links the entry, since each entry is linked in exactly
        // one chain of one set.
        var head = reference;
        var depth = 0;
        while (slots.At(head).Previous != 0)
        {
            head = slots.At(head).Previous;
            depth++;
        }

        var active = texts.ActiveBuckets;
        var inActive = active.Head(active.Bucket(slot.Hash)) == head;
        var set = inActive ? active : texts.OldBuckets;
        Assert.NotNull(set);
        var bucket = set.Bucket(slot.Hash);
        Assert.Equal(head, set.Head(bucket));
        return new TextEntry(id, address, ordinal, inActive ? TextBucketSetEnum.Active : TextBucketSetEnum.Old, bucket, depth,
            slot.References);
    }
}
