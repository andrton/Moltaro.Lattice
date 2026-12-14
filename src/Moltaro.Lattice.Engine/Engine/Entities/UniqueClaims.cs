using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Entities;

// The unique values a prepared batch claims and frees, in the order already used
// to validate that batch (ChangePublisher.FindTakenInIndex). Only the publisher's
// scratch is reused. The batch keeps its own copy of addresses and handles until
// publication or withdrawal, under its member estimates and the write lock.
// See docs/design/write-path.md, "A write batch".
internal sealed class UniqueClaims(ChangePublisher publisher, Arena arena)
{
    private readonly List<(EntityTable Table, int Index, ArenaAddress[] Claimed, ulong[] Freed)> _indexes = [];

    public void Add(EntityTable table, int index, ReadOnlySpan<(int Place, ArenaAddress Root)> claimed, ReadOnlySpan<ulong> freed)
    {
        var roots = new ArenaAddress[claimed.Length];
        for (var place = 0; place < claimed.Length; place++)
        {
            roots[place] = claimed[place].Root;
        }

        _indexes.Add((table, index, roots, freed.ToArray()));
    }

    public bool Claims(in PreparedChange change)
    {
        var layout = change.Table.Layout;
        var mine = new RootReader(arena, layout, change.Root);

        foreach (var (table, index, roots, _) in _indexes)
        {
            if (roots.Length == 0 || !ReferenceEquals(table, change.Table) || !publisher.SetsValue(change, index) || table.Indexes[index].Layout.HasNull(mine))
            {
                continue;
            }

            var order = table.Indexes[index].Order;
            var (low, high) = (0, roots.Length - 1);
            while (low <= high)
            {
                var middle = low + ((high - low) / 2);
                var compared = order.CompareKeys(mine, new RootReader(arena, layout, roots[middle]));
                if (compared == 0)
                {
                    return true;
                }

                (low, high) = compared < 0 ? (low, middle - 1) : (middle + 1, high);
            }
        }

        return false;
    }

    // Root handles identify owners across all tables of one database.
    public bool Frees(RootHandle owner, int index)
    {
        foreach (var entry in _indexes)
        {
            if (entry.Index == index && entry.Freed.AsSpan().BinarySearch(owner.Packed) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
