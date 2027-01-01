using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;

namespace Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

// A search of an index of Shelf, or a condition on one: a shelf matches when one of its keys does.
internal sealed record ShelfSearch(ShelfIndex Index, EverySearch Search)
{
    public bool Matches(ShelfRow shelf) => Index.EntriesOf(shelf).Any(entry => Index.Index.Model.Matches(Search.Asked, entry.Key));

    public List<ModelEntry> Answer(IEnumerable<ShelfRow> shelves, bool reverse) =>
        Index.Index.Model.Answer(shelves.SelectMany(Index.EntriesOf), Search.Asked with { Reverse = reverse });

    public (string Index, IndexKey Key) Ask(Random random) => (Index.Name, Search.Key(random));

    public override string ToString() => Search.ToString();
}
