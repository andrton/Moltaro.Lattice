using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Sets;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Storage.Ordered;

namespace Moltaro.Lattice.Engine.Indexes;

// The keys that one search, or one condition of it, looks for in an index, bound to its fields: one, or one for each of the
// several values of its set, in the order of the index. The entries of each lie apart from those of the others, in that
// order. It stands at one of them, so it belongs to one caller.
internal struct IndexKeys
{
    // What a value and the head of an array take in memory.
    private const int ValueBytes = 32;

    private const int ArrayHeadBytes = 24;

    // The place of the set in the key.
    private readonly int _place;

    // The values of the set in the order of the index, no two equal, at the start of the array; null without a set.
    private readonly IndexValue[]? _values;

    private IndexKey _key;

    private IndexKeys(in IndexKey key, int count)
    {
        _key = key;
        Count = count;

        if (key.HasSet)
        {
            _place = key.SetPlace;
            _values = key.ValueAt(_place).Several;
        }
    }

    public int Count { get; }

    // The key it stands at; the bound key with its set before the first one.
    [UnscopedRef]
    public readonly ref readonly IndexKey Key => ref _key;

    // What the values given, equal ones too, count against the memory limit of a read; 0 for one key and for none.
    public readonly long Bytes => _values is null or [] ? 0 : ArrayHeadBytes + ((long)ValueBytes * _values.Length);

    // For the tests of the engine (exception X3, docs/work/exceptions.md).
    public readonly Array? Values => _values;

    // Binds the key to the fields of the index and puts the values of its set in order. A set in which one value is left gives
    // the key of that value, without a set. ArgumentException for a key the index cannot serve.
    public static IndexKeys Of(IndexLayout layout, in IndexKey key)
    {
        var bound = IndexCriteria.Prepare(layout.Index, key);

        if (!bound.HasSet)
        {
            return new IndexKeys(bound, 1);
        }

        var place = bound.SetPlace;
        var values = bound.ValueAt(place).Several!;
        var count = ValueOrder.SortDistinct(layout, place, values);

        return new IndexKeys(count == 1 ? bound.WithValueAt(place, values[0]) : bound, count);
    }

    // Those of a condition, for one search.
    public static IndexKeys Of<TEntity>(LatticeIndexCondition<TEntity> condition)
        where TEntity : class => new(condition.Key.WithOwnArray(), condition.Count);

    // Moves to the key at the place, 0 to Count less one.
    public void StandAt(int place)
    {
        if (_values is not null)
        {
            _key = _key.WithValueAt(_place, _values[place]);
        }
    }
}
