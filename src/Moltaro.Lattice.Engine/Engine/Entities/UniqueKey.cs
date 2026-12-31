using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Entities;

// The full key of a unique index as a read of one entity takes it (EntityTable.TryRead, TryView), in the place of a primary
// key: the place of the index among the declared ones, and the key as the tree is searched for it. It is made outside the
// protection of reads, over a scratch of the caller, and holds for every load, since all of them lay out the index alike.
internal readonly ref struct UniqueKey
{
    private readonly SearchKey _key;

    public UniqueKey(int place, SearchKey key)
    {
        Place = place;
        _key = key;
    }

    public int Place { get; }

    // By reference, so that a look does not copy it.
    [UnscopedRef]
    public ref readonly SearchKey Key => ref _key;
}
