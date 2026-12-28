using System.Collections;
using Moltaro.Lattice.Engine.Entities;

namespace Moltaro.Lattice.Engine.Sets;

// The enumeration of the entities of one entity type. Every enumerator is a pass of its own, which begins with
// GetEnumerator, in the load the database serves then, and each MoveNext is one step of it (SetOperations.Next).
//
// Written by hand, because an iterator of C# ends after the first exception it meets and then returns false, as if the
// enumeration were complete. Here a step that throws leaves the pass as it was, and the next MoveNext takes it again.
internal sealed class Enumeration<TCopy, TResult> : IEnumerable<TResult>
    where TCopy : struct, IRootCopy<TResult>
    where TResult : class
{
    private readonly SetOperations _operations;

    private readonly TCopy _prototype;

    public Enumeration(SetOperations operations, TCopy prototype)
    {
        _operations = operations;
        _prototype = prototype;
    }

    public IEnumerator<TResult> GetEnumerator() => new Enumerator(_operations, _prototype);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class Enumerator : IEnumerator<TResult>
    {
        private readonly SetOperations _operations;

        private readonly TCopy _prototype;

        // Null once the pass has ended or the enumerator was disposed.
        private EntityPass? _pass;

        private TResult? _current;

        public Enumerator(SetOperations operations, TCopy prototype)
        {
            _operations = operations;
            _prototype = prototype;
            _pass = operations.StartPass();
        }

        public TResult Current => _current!;

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (_pass is null)
            {
                return false;
            }

            var result = _operations.Next<TCopy, TResult>(_pass, _prototype);

            if (result is null)
            {
                _pass = null;
                _current = null;

                return false;
            }

            _current = result;

            return true;
        }

        public void Reset() => throw new NotSupportedException("An enumeration of entities cannot be reset; start a new one.");

        public void Dispose()
        {
            _pass = null;
            _current = null;
        }
    }
}
