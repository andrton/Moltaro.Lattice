using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// An index of Shelf and the keys a shelf has in it, one for each member, equal ones included; one alone in an index over
// fields of the shelf.
internal sealed record ShelfIndex(EveryIndex Index, Func<ShelfRow, IEnumerable<object?[]>> KeysOf)
{
    public string Name => Index.Name;

    // The entries of the shelf: each different key once.
    public IEnumerable<ModelEntry> EntriesOf(ShelfRow shelf)
    {
        var entries = new List<ModelEntry>();

        foreach (var key in KeysOf(shelf))
        {
            if (entries.TrueForAll(entry => Index.Model.CompareKeys(entry.Key, key) != 0))
            {
                entries.Add(new ModelEntry(shelf.Id, key));
            }
        }

        return entries;
    }

    public override string ToString() => Index.ToString();
}
