using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;

namespace Moltaro.Lattice.Engine.Entities;

// The copy of a search with conditions: the copy given, of the roots that meet every condition of the search
// (docs/design/ordered-index.md, "Conditions on several indexes"). The conditions are the search's own. The copy is used where
// the parameter holds it, never through a read-only field: it keeps in itself what it made and rented.
internal struct MatchingCopy<TCopy, TResult>(TCopy copy, SearchCondition[] conditions) : IRootCopy<TResult>, IHasConditions
    where TCopy : struct, IRootCopy<TResult>
    where TResult : class
{
    public readonly bool Accepts(in RootReader reader, RootHandle identity, ref int passed)
    {
        foreach (ref var condition in conditions.AsSpan())
        {
            if (!condition.IsMetBy(reader, identity, ref passed))
            {
                return false;
            }
        }

        return true;
    }

    public void Copy(in RootReader reader, in RevisionParts state) => copy.Copy(reader, state);

    public TResult Build() => copy.Build();

    public void Return() => copy.Return();
}
