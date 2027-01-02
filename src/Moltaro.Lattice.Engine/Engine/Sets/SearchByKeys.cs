using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Sets;

// One search by each of its keys after the other, in the order of the index or its reverse, with conditions on indexes or
// none; by one key and without conditions it is an ordinary search (SetIndex). The keys share what was returned, the Offset
// and the read limits (docs/design/ordered-index.md, "A set of values" and "Conditions on several indexes"). It belongs to
// one caller, as an IndexSearch does.
internal struct SearchByKeys
{
    private readonly SetOperations _operations;

    // Where a table keeps the index.
    private readonly int _index;

    // The index of the load the search began in, once it has begun.
    private SecondaryIndex? _indexOfLoad;

    private IndexKeys _keys;

    // How many of the keys the search has begun with.
    private int _begun;

    // The search's own; null once it has let go of them.
    private SearchCondition[]? _conditions;

    private IndexSearch _search;

    public SearchByKeys(SetOperations operations, int index, in IndexKeys keys, SearchCondition[] conditions)
    {
        _operations = operations;
        _index = index;
        _keys = keys;
        _conditions = conditions;
    }

    // For the tests of the engine (exception X3, docs/work/exceptions.md): the values of the set, the conditions and what the
    // search remembers, null once it has let go of them.
    public readonly (Array? Values, Array? Conditions, WalkProgress? Progress) Held => (_keys.Values, _conditions, _search.Progress);

    // Begins a forward search for a lazy Find, in the load the database serves now.
    public void Start()
    {
        TakeIndexes();
        _search = new IndexSearch(_operations.Reads, _indexOfLoad!, _keys.Key);
        StandBeforeTheKeys();
    }

    // The same for Find with options, in the chosen direction, skipping Offset matches.
    public void Start(bool reverse, int offset)
    {
        TakeIndexes();
        _search = new IndexSearch(_operations.Reads, _indexOfLoad!, _keys.Key, reverse, offset);
        StandBeforeTheKeys();
    }

    // The next entity, of the key the search is at or of the first one after it that has any; null at the end. An entity
    // whose build fails is read again by the next call, since the search goes on to a key only from a step that found
    // nothing more.
    public TResult? Next<TCopy, TResult>(TCopy prototype)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        try
        {
            var copy = new MatchingCopy<TCopy, TResult>(prototype, _conditions!);

            while (true)
            {
                var found = _operations.Next<MatchingCopy<TCopy, TResult>, TResult>(ref _search, _indexOfLoad!, _keys.Key, copy);

                if (found is not null)
                {
                    return found;
                }

                if (!TryStartNextKey())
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

    // For Find with options, once it has returned its Limit: whether a match follows, of this key or of any after it.
    public bool HasMore()
    {
        do
        {
            if (_operations.HasMore(ref _search, _indexOfLoad!, _keys.Key, _conditions!, default))
            {
                return true;
            }
        }
        while (TryStartNextKey());

        return false;
    }

    // How many entities the keys find, each once. An Offset passes over matches and copies none, so a count is a search whose
    // Offset never runs out. A value of a unique index counts one entity at most, as a search by it returns one: while a batch
    // moves the value, the index holds the entries of two.
    public int Count()
    {
        // Nothing can be met again after the one entity of the only key, so that it is not remembered.
        if (_keys.Count == 1 && _search.EndsAtItsEntity)
        {
            return HasMore() ? 1 : 0;
        }

        var counted = 0;

        do
        {
            var most = _search.EndsAtItsEntity ? 1 : int.MaxValue;

            _search.Offset = most;
            _operations.HasMore(ref _search, _indexOfLoad!, _keys.Key, _conditions!, default);
            counted += most - _search.Offset;
        }
        while (TryStartNextKey());

        return counted;
    }

    // Counts bytes the answer of Find with options holds (SetOperations.Hold).
    public void Hold(long bytes) => _operations.Hold(ref _search, _indexOfLoad!, bytes, default);

    // Lets go of the keys, the conditions and what the search remembers. A step after it walks nothing and is refused as the
    // last was.
    public void LetGo()
    {
        _keys = default;
        _conditions = null;
        _search.Progress = null;
        StandBeforeTheKeys();
    }

    // The indexes of the search and of its conditions, all of one load: a child can end a load between two looks at it.
    private void TakeIndexes()
    {
        var indexes = _operations.TableForManySteps().Indexes;

        _indexOfLoad = indexes[_index];

        foreach (ref var condition in _conditions.AsSpan())
        {
            condition.TakeIndex(indexes);
        }
    }

    // The search has nothing to walk, as one whose end a step saw, so that its next step only looks at the state of the
    // database and at the limits (EntityTable.StepWithoutWalk).
    private void StandBeforeTheKeys() => _search.EndsAt = 1;

    // Goes on to the next key, false after the last. The first one begins what the search remembers, with the values of
    // every set, its own and those of its conditions, counted against the memory limit.
    private bool TryStartNextKey()
    {
        if (_begun >= _keys.Count)
        {
            return false;
        }

        if (_begun == 0)
        {
            _search.Progress = new WalkProgress(_operations.Table.Keys);
            Hold(BytesOfSets());
        }

        _keys.StandAt(_search.Reverse ? _keys.Count - 1 - _begun : _begun);
        _begun++;
        _search.StartOver(_indexOfLoad!, _keys.Key);

        return true;
    }

    private readonly long BytesOfSets()
    {
        var bytes = _keys.Bytes;

        foreach (ref readonly var condition in _conditions.AsSpan())
        {
            bytes += condition.Bytes;
        }

        return bytes;
    }
}
