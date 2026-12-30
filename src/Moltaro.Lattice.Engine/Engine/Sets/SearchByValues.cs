using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Sets;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Sets;

// One search by a key with a set of values: a search for each value after the other, in the order of the index or its
// reverse, which share the keys returned, the Offset and the read limits (docs/design/ordered-index.md, "A set of
// values"). It belongs to one caller, as an IndexSearch does.
internal struct SearchByValues
{
    // What a value and the head of an array take in memory.
    private const int ValueBytes = 32;

    private const int ArrayHeadBytes = 24;

    private readonly SetOperations _operations;

    // Where a table keeps the index.
    private readonly int _index;

    // The index of the load the search began in, once it has begun.
    private SecondaryIndex? _indexOfLoad;

    // The place of the set in the key.
    private readonly int _place;

    // The values in the order of the index, no two equal, at the start of the array; the search's own.
    private IndexValue[]? _values;

    private readonly int _count;

    // How many of the values the search has begun with.
    private int _begun;

    // The key of the value it is at; the key with the set before the first one.
    private IndexKey _key;

    private IndexSearch _search;

    // Binds the key to the fields of the index and puts its values in order. ArgumentException for a key the index cannot
    // serve.
    public SearchByValues(SetOperations operations, int index, in IndexKey key)
    {
        var layout = operations.Table.Indexes[index].Layout;

        _operations = operations;
        _index = index;
        _key = IndexCriteria.Prepare(layout.Index, key);
        _place = _key.SetPlace;
        _values = _key.ValueAt(_place).Several!;
        _count = ValueOrder.SortDistinct(layout, _place, _values);
    }

    // For the tests of the engine (exception X3, docs/work/exceptions.md): the values and what the search remembers, null
    // once it has let go of them.
    public readonly (Array? Values, WalkProgress? Progress) Held => (_values, _search.Progress);

    // Begins a forward search for a lazy Find, in the load the database serves now.
    public void Start()
    {
        _search = _operations.StartSearch(_index, _key, out _indexOfLoad);
        StandBeforeTheValues();
    }

    // The same for Find with options, in the chosen direction, skipping Offset matches.
    public void Start(bool reverse, int offset)
    {
        _search = _operations.StartSearch(_index, _key, reverse, offset, out _indexOfLoad);
        StandBeforeTheValues();
    }

    // The next entity, of the value the search is at or of the first one after it that has any; null at the end. An entity
    // whose build fails is read again by the next call, since the search goes on to a value only from a step that found
    // nothing more.
    public TResult? Next<TCopy, TResult>(TCopy prototype)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        try
        {
            while (true)
            {
                var found = _operations.Next<TCopy, TResult>(ref _search, _indexOfLoad!, _key, prototype);

                if (found is not null)
                {
                    return found;
                }

                if (!TryStartNextValue())
                {
                    _search.Progress = null;

                    return null;
                }
            }
        }
        finally
        {
            // Over: at the end, or refused for good (IndexSearch.CheckRound, CheckMemory, RefuseForState).
            if (_search.Progress is null)
            {
                LetGo();
            }
        }
    }

    // For Find with options, once it has returned its Limit: whether a match follows, of this value or of any after it.
    public bool HasMore()
    {
        do
        {
            if (_operations.HasMore(ref _search, _indexOfLoad!, _key, default))
            {
                return true;
            }
        }
        while (TryStartNextValue());

        return false;
    }

    // Counts bytes the answer of Find with options holds (SetOperations.Hold).
    public void Hold(long bytes) => _operations.Hold(ref _search, _indexOfLoad!, bytes, default);

    // Lets go of the values and of what the search remembers. A step after it walks nothing and is refused as the last was.
    public void LetGo()
    {
        _values = null;
        _key = default;
        _search.Progress = null;
        StandBeforeTheValues();
    }

    // The search has nothing to walk, as one whose end a step saw, so that its next step only looks at the state of the
    // database and at the limits (EntityTable.StepWithoutWalk).
    private void StandBeforeTheValues() => _search.EndsAt = 1;

    // Goes on to the next value, false after the last. The first one begins what the search remembers, with the values
    // counted against the memory limit.
    private bool TryStartNextValue()
    {
        if (_begun == _count)
        {
            return false;
        }

        if (_begun == 0)
        {
            _search.Progress = new WalkProgress(_operations.Table.Keys);
            Hold(ArrayHeadBytes + ((long)ValueBytes * _values!.Length));
        }

        var next = _search.Reverse ? _count - 1 - _begun : _begun;

        _key = _key.WithValueAt(_place, _values![next]);
        _begun++;
        _search.StartOver(_indexOfLoad!, _key);

        return true;
    }
}
