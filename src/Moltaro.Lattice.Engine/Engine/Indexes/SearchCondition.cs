using Moltaro.Lattice.Access;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Indexes;

// One condition of one search: an index, and the keys of which an entity has to have one there
// (docs/design/ordered-index.md, "Conditions on several indexes"). The search has its own, which looks at a key by moving to
// it, and gives it the index of the load it begins in.
internal struct SearchCondition
{
    // Where a table keeps the index.
    private readonly int _place;

    private IndexKeys _keys;

    private SecondaryIndex? _index;

    private SearchCondition(int place, in IndexKeys keys)
    {
        _place = place;
        _keys = keys;
    }

    // What the values of its set count against the memory limit of a read.
    public readonly long Bytes => _keys.Bytes;

    // The conditions of one search of the entity type the owner stands for. ArgumentException for a null and for one that
    // another owner made (LatticeIndexCondition.Owner).
    public static SearchCondition[] Of<TEntity>(object owner, ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions)
        where TEntity : class
    {
        if (conditions.IsEmpty)
        {
            return [];
        }

        var made = new SearchCondition[conditions.Length];

        for (var place = 0; place < made.Length; place++)
        {
            var condition = conditions[place];

            if (condition is null)
            {
                throw new ArgumentException("A condition of a search is null; make one with Condition of an index.", nameof(conditions));
            }

            if (condition.Owner != owner)
            {
                throw new ArgumentException("A condition of a search was made by an index of another entity type or another database.", nameof(conditions));
            }

            made[place] = new SearchCondition(condition.Place, IndexKeys.Of(condition));
        }

        return made;
    }

    // Takes its index from those of the load the search begins in.
    public void TakeIndex(ReadOnlySpan<SecondaryIndex> ofLoad) => _index = ofLoad[_place];

    // Inside the protection of reads: whether the root, the state of the entity the search has taken, meets the condition. The
    // members it looks at count to what the round has passed; an index over fields has none, and is not asked to count.
    public bool IsMetBy(in RootReader root, RootHandle identity, ref int passed) => _index!.IsOverMembers
        ? _index.HasMemberWithOneOf(root, identity, ref _keys, ref passed)
        : _index.HasOneOf(root, identity, ref _keys);
}
