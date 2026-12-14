using Moltaro.Lattice.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes;

// The shape of a B+tree that the tree of an index keeps through every change and every build
// (docs/design/ordered-index.md, "Nodes in the arena", "Writes"): the entries lie in the order of the index;
// separator i of an inner node is above every entry below child i and at or below every entry below child
// i + 1; every leaf lies at level 0 and holds an entry, and every child lies one level below its parent; the
// root lies at the height of the tree. Read by the walk of the tree (OrderedTree.Nodes), under the lock of
// the writes when the index belongs to a database.
internal static class TreeShape
{
    // The entries of the leaves in the order of the tree, once its shape is checked.
    public static List<byte[]> EntriesOf(SecondaryIndex index)
    {
        var nodes = index.Tree.Nodes();
        var entries = new List<byte[]>();
        var next = 0;

        if (nodes.Count > 0)
        {
            Assert.Equal(index.Tree.Height - 1, nodes[0].Level);
            Walk(nodes, ref next, index.Order, lower: null, upper: null, entries);
        }

        Assert.Equal(nodes.Count, next);

        for (var place = 1; place < entries.Count; place++)
        {
            Assert.True(index.Order.Compare(entries[place - 1], entries[place]) < 0, $"The entries at {place - 1} and {place} are out of order.");
        }

        return entries;
    }

    // The node at next of the walk and its subtree, every entry of which lies at or above lower and below
    // upper.
    private static void Walk(List<(int Level, List<byte[]> Items, int RunLength)> nodes, ref int next, IndexOrder order, byte[]? lower, byte[]? upper, List<byte[]> entries)
    {
        var (level, items, _) = nodes[next++];

        foreach (var item in items)
        {
            Assert.True(lower is null || order.Compare(lower, item) <= 0, "An entry or a separator lies below its lower bound.");
            Assert.True(upper is null || order.Compare(item, upper) < 0, "An entry or a separator lies at or above its upper bound.");
        }

        if (level == 0)
        {
            Assert.NotEmpty(items);
            entries.AddRange(items);

            return;
        }

        for (var child = 0; child <= items.Count; child++)
        {
            Assert.Equal(level - 1, nodes[next].Level);
            Walk(nodes, ref next, order, child == 0 ? lower : items[child - 1], child == items.Count ? upper : items[child], entries);
        }
    }
}
