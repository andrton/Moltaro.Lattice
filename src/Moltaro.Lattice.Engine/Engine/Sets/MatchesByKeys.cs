using System.Collections;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;

namespace Moltaro.Lattice.Engine.Sets;

// The entities a lazy search by several values or with conditions finds (SearchByKeys), one object that is the enumerable
// and its first enumerator, as IndexMatches is for any other. Every further GetEnumerator is a search of its own, with its
// own keys and conditions, which begins in the load the database serves then. At its end, on Dispose and at a refusal a
// search lets go of them and of what it remembers.
internal sealed class MatchesByKeys<TCopy, TResult> : IEnumerable<TResult>, IEnumerator<TResult>
    where TCopy : struct, IRootCopy<TResult>
    where TResult : class
{
    // Made and not enumerated yet; enumerated, as its own first enumerator or as a later one; ended or
    // disposed.
    private const int Made = 0;

    private const int Enumerating = 1;

    private const int Ended = 2;

    private readonly SetOperations _operations;

    // The key and the conditions as they were given, for a further search.
    private readonly IndexKey _key;

    private readonly LatticeIndexCondition<TResult>[]? _conditions;

    private readonly TCopy _prototype;

    private SearchByKeys _search;

    private TResult? _current;

    // Where a table keeps the index.
    private readonly int _place;

    private int _state;

    // The first search is given, made of the key and the conditions and not begun.
    public MatchesByKeys(SetOperations operations, int place, in IndexKey key, LatticeIndexCondition<TResult>[]? conditions, TCopy prototype,
        in SearchByKeys search)
    {
        _operations = operations;
        _place = place;
        _key = key;
        _conditions = conditions;
        _prototype = prototype;
        _search = search;
    }

    // For the tests of the engine (exception X3, docs/work/exceptions.md).
    public (Array? Values, Array? Conditions, WalkProgress? Progress) Held => _search.Held;

    public TResult Current => _current!;

    object IEnumerator.Current => Current;

    public IEnumerator<TResult> GetEnumerator()
    {
        var isFirst = Interlocked.CompareExchange(ref _state, Enumerating, Made) == Made;
        var matches = isFirst ? this : Another();

        matches._search.Start();

        return matches;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool MoveNext()
    {
        if (_state != Enumerating)
        {
            return false;
        }

        _current = _search.Next<TCopy, TResult>(_prototype);

        if (_current is null)
        {
            _state = Ended;
        }

        return _current is not null;
    }

    public void Reset() => throw new NotSupportedException("A search through an index cannot be reset; start a new one.");

    public void Dispose()
    {
        _state = Ended;
        _current = null;
        _search.LetGo();
    }

    private MatchesByKeys<TCopy, TResult> Another()
    {
        var search = _operations.PrepareSearch<TResult>(_place, _operations.BindKeys(_place, _key), _conditions);

        return new MatchesByKeys<TCopy, TResult>(_operations, _place, _key, _conditions, _prototype, search) { _state = Enumerating };
    }
}
