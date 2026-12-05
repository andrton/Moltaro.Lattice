using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// What an insert did to the leaf it went into, for the tests of the split at the insert point
// (docs/design/ordered-index.md, "Writes"), told from one descent before the insert and one after it
// (OrderedTree.Seek), with nothing of the nodes kept. Before: the place p the entry takes in its leaf, the
// count n of the leaf, the bytes of the entries before p and of the leaf with the new entry, offsets
// included, and whether the leaf is the last. After: the count of the leaf that holds the entry, and its
// place there. A leaf that fits the entry is copied (None). Otherwise:
// - at the end of the full last leaf, the entry alone in a leaf of its own (Appended);
// - at p == n of another leaf, the entry alone in a leaf of its own as well, the leaf rewritten whole
//   (AtTheEnd), which a split in the middle never leaves, since its second half holds the entries that
//   pass the middle;
// - the entry last of a first part of the entries before p and itself (FormA), or first of a second part
//   with more entries after it, the first part the entries before p alone (FormB), when that first part
//   holds more than half the bytes of the edited leaf: a split in the middle leaves its first half half
//   of them or less (OrderedTree.SplitOf), so a first part of the same entries means the insert point;
// - any other split is in the middle (Middle).
// For the tests that work the parts of an index themselves, in one thread, between two publications.
internal readonly record struct SplitWatch(int Count, int Place, int BytesBefore, int Edited, bool IsLast)
{
    public static SplitWatch Before(SecondaryIndex index, ReadOnlySpan<byte> entry)
    {
        var offset = OffsetOf(index);
        var found = index.Tree.Seek(entry, SeekSideEnum.AtOrAfter);

        if (found.IsEmpty)
        {
            return new SplitWatch(0, 0, 0, entry.Length + offset, IsLast: true);
        }

        var leaf = found.Leaf;
        var before = 0;

        for (var place = 0; place < found.Place; place++)
        {
            before += leaf.EntryAt(place).Length + offset;
        }

        return new SplitWatch(leaf.Count, found.Place, before, leaf.UsedBytes + entry.Length + offset, !found.HasFence);
    }

    // Once the entry is inserted: what the insert did.
    public SplitKindEnum After(SecondaryIndex index, ReadOnlySpan<byte> entry)
    {
        if (Edited <= index.Layout.PayloadBytes - NodeHeader.Size)
        {
            return SplitKindEnum.None;
        }

        var found = index.Tree.Seek(entry, SeekSideEnum.AtOrAfter);
        var count = found.Leaf.Count;
        var half = Edited / 2;
        var entryBytes = entry.Length + OffsetOf(index);

        if (Place == Count && count == 1)
        {
            return IsLast ? SplitKindEnum.Appended : SplitKindEnum.AtTheEnd;
        }

        if (Place < Count && found.Place == count - 1 && count == Place + 1 && BytesBefore + entryBytes > half)
        {
            return SplitKindEnum.FormA;
        }

        if (Place < Count && found.Place == 0 && count == Count - Place + 1 && BytesBefore > half)
        {
            return SplitKindEnum.FormB;
        }

        return SplitKindEnum.Middle;
    }

    // Whether the kind is one of the splits at the insert point.
    public static bool AtTheInsertPoint(SplitKindEnum kind) => kind is SplitKindEnum.FormA or SplitKindEnum.FormB or SplitKindEnum.AtTheEnd;

    private static int OffsetOf(SecondaryIndex index) => index.Layout.HasText ? IndexLayout.OffsetBytes : 0;
}
