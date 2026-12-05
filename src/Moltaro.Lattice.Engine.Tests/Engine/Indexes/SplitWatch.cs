using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// What an insert did to the leaf it went into, for the tests of the split at the insert point
// (docs/design/ordered-index.md, "Writes"), told from one descent before the insert and one after it
// (OrderedTree.Seek), with nothing of the nodes kept. Before: the place p the entry takes in its leaf, the
// count n of the leaf, the bytes of the leaf with the new entry, offsets included, whether the leaf is the
// last, and where a split in the middle of the edited leaf falls: the entries of its first half, counted by
// the rule of OrderedTree.SplitOf from the bytes of the entries. After: the count of the leaf that holds
// the entry, and its place there, from which the entries of the first part of the split follow: that count
// when the entry kept its place p, in the first part, otherwise p less its place in the second part. A leaf
// that fits the entry is copied (None). Otherwise:
// - a first part of exactly the entries a split in the middle gives is that split (Middle);
// - at p == n, the entry alone in a leaf of its own: at the end of the full last leaf (Appended), or of
//   another leaf, rewritten whole (AtTheEnd);
// - a first part that ends with the new entry (FormA), or a second part that begins with it (FormB).
// A split that is none of these is neither in the middle nor at the insert point, and fails the test that
// watches it with InvalidOperationException. For the tests that work the parts of an index themselves, in
// one thread, between two publications.
internal readonly record struct SplitWatch(int Count, int Place, int Edited, bool IsLast, int MiddleSplit)
{
    public static SplitWatch Before(SecondaryIndex index, ReadOnlySpan<byte> entry)
    {
        var offset = OffsetOf(index);
        var found = index.Tree.Seek(entry, SeekSideEnum.AtOrAfter);

        if (found.IsEmpty)
        {
            return new SplitWatch(0, 0, entry.Length + offset, IsLast: true, MiddleSplit: 1);
        }

        var leaf = found.Leaf;
        var edited = leaf.UsedBytes + entry.Length + offset;

        return new SplitWatch(leaf.Count, found.Place, edited, !found.HasFence, MiddleSplitOf(leaf, found.Place, entry.Length, offset, edited));
    }

    // Once the entry is inserted: what the insert did.
    public SplitKindEnum After(SecondaryIndex index, ReadOnlySpan<byte> entry)
    {
        if (Edited <= index.Layout.PayloadBytes - NodeHeader.Size)
        {
            return SplitKindEnum.None;
        }

        var found = index.Tree.Seek(entry, SeekSideEnum.AtOrAfter);
        var split = found.Place == Place ? found.Leaf.Count : Place - found.Place;

        if (split == MiddleSplit)
        {
            return SplitKindEnum.Middle;
        }

        if (Place == Count && split == Count)
        {
            return IsLast ? SplitKindEnum.Appended : SplitKindEnum.AtTheEnd;
        }

        if (split == Place + 1)
        {
            return SplitKindEnum.FormA;
        }

        if (split == Place)
        {
            return SplitKindEnum.FormB;
        }

        throw new InvalidOperationException($"An insert at place {Place} of a leaf of {Count} entries split it after {split} entries, neither in the middle, after {MiddleSplit}, nor at the insert point.");
    }

    // Whether the kind is one of the splits at the insert point.
    public static bool AtTheInsertPoint(SplitKindEnum kind) => kind is SplitKindEnum.FormA or SplitKindEnum.FormB or SplitKindEnum.AtTheEnd;

    // The entries of the first half of a split in the middle of the leaf with the new entry at its place, as
    // OrderedTree.SplitOf counts them: the entries from the first while they take half the bytes of the
    // edited leaf or less, one entry left for the second half and one taken at least.
    private static int MiddleSplitOf(IndexNode leaf, int place, int entryBytes, int offset, int edited)
    {
        var half = edited / 2;
        var count = leaf.Count + 1;
        var bytes = 0;
        var split = 0;

        while (split < count - 1)
        {
            var length = entryBytes;

            if (split < place)
            {
                length = leaf.EntryAt(split).Length;
            }
            else if (split > place)
            {
                length = leaf.EntryAt(split - 1).Length;
            }

            if (bytes + length + offset > half)
            {
                break;
            }

            bytes += length + offset;
            split++;
        }

        return Math.Max(split, 1);
    }

    private static int OffsetOf(SecondaryIndex index) => index.Layout.HasText ? IndexLayout.OffsetBytes : 0;
}
