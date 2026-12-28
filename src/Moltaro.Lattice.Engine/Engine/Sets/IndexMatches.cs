using System.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;

namespace Moltaro.Lattice.Engine.Sets;

// The entities a search through an index finds, written by hand for the reason Enumeration gives. One object is the
// enumerable and its first enumerator, so that a search that returns one entity allocates this object and the entity.
// Every further GetEnumerator is a search of its own, which begins in the load the database serves then.
//
// At its end, on Dispose and at a step that is refused, the search lets go of what it remembered (Entities.WalkProgress):
// an application that keeps the enumerable keeps only this object.
internal sealed class IndexMatches<TCopy, TResult> : IEnumerable<TResult>, IEnumerator<TResult>
    where TCopy : struct, IRootCopy<TResult>
    where TResult : class
{
    // Made and not enumerated yet; enumerated, as its own first enumerator or as a later one; ended or
    // disposed.
    private const int Made = 0;

    private const int Enumerating = 1;

    private const int Ended = 2;

    private readonly SetOperations _operations;

    // The index of the load the search began in, once it has begun.
    private SecondaryIndex? _index;

    // The key, bound to the fields of the index, the one copy of it the search holds.
    private readonly IndexKey _key;

    private readonly TCopy _prototype;

    private IndexSearch _search;

    private TResult? _current;

    // Where a table keeps the index.
    private readonly int _place;

    private int _state;

    public IndexMatches(SetOperations operations, int place, in IndexKey key, TCopy prototype)
    {
        _operations = operations;
        _place = place;
        _key = key;
        _prototype = prototype;
    }

    // For the tests of the engine (exception X3, docs/work/exceptions.md): what the search remembers between
    // two steps (Entities.IndexSearch.Progress), null while it remembers nothing.
    public WalkProgress? Progress => _search.Progress;

    public TResult Current => _current!;

    object IEnumerator.Current => Current;

    public IEnumerator<TResult> GetEnumerator()
    {
        var isFirst = Interlocked.CompareExchange(ref _state, Enumerating, Made) == Made;
        var search = isFirst ? this : new IndexMatches<TCopy, TResult>(_operations, _place, _key, _prototype) { _state = Enumerating };

        search._search = _operations.StartSearch(_place, _key, out search._index);

        return search;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool MoveNext()
    {
        if (_state != Enumerating)
        {
            return false;
        }

        var result = _operations.Next<TCopy, TResult>(ref _search, _index!, _key, _prototype);

        if (result is null)
        {
            _state = Ended;
            _current = null;
            _search.Progress = null;

            return false;
        }

        _current = result;

        return true;
    }

    public void Reset() => throw new NotSupportedException("A search through an index cannot be reset; start a new one.");

    public void Dispose()
    {
        _state = Ended;
        _current = null;
        _search.Progress = null;
    }
}
