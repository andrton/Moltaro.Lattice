using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.TestSupport.Enumeration;

// The two forms of an enumeration of one entity type, so that one test states a behavior of each:
// through the class of the entity type or by name (ILatticeSet<TEntity>.Enumerate and that of
// ILatticeSet), each under the read limits of the options of its database.
//
// A form is given as an asynchronous sequence of the items a test compares, which the test's selectors
// make from each entity as its step returns it. Every step of the sequence is exactly one step of the
// enumeration, on the thread that takes it: MoveNextAsync calls MoveNext. So a test that steps through
// the sequence steps through the enumeration, code it runs between two steps of the sequence runs
// between two steps of the enumeration, and a step that fails throws from MoveNextAsync. The sequence
// is no iterator of C#, which ends at the first exception it meets: a step after one that threw is a
// step of the enumeration again, so that a test can state what a further step does.
internal static class EnumerationForms
{
    public const string ByClass = "by class";

    public const string ByName = "by name";

    public static IReadOnlyList<string> All { get; } = [ByClass, ByName];

    public static IAsyncEnumerable<TItem> Of<TEntity, TItem>(
        string form,
        ILatticeSet<TEntity> classes,
        ILatticeSet records,
        Func<TEntity, TItem> fromEntity,
        Func<LatticeRecord, TItem> fromRecord)
        where TEntity : class => form switch
        {
            ByClass => new SynchronousSteps<TEntity, TItem>(classes.Enumerate(), fromEntity),
            ByName => new SynchronousSteps<LatticeRecord, TItem>(records.Enumerate(), fromRecord),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, "No such form of an enumeration."),
        };

    // A synchronous enumeration, one MoveNext for each MoveNextAsync.
    private sealed class SynchronousSteps<TEntity, TItem> : IAsyncEnumerable<TItem>
    {
        private readonly IEnumerable<TEntity> _source;

        private readonly Func<TEntity, TItem> _select;

        public SynchronousSteps(IEnumerable<TEntity> source, Func<TEntity, TItem> select)
        {
            _source = source;
            _select = select;
        }

        public IAsyncEnumerator<TItem> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Enumerator(_source.GetEnumerator(), _select);

        private sealed class Enumerator : IAsyncEnumerator<TItem>
        {
            private readonly IEnumerator<TEntity> _steps;

            private readonly Func<TEntity, TItem> _select;

            public Enumerator(IEnumerator<TEntity> steps, Func<TEntity, TItem> select)
            {
                _steps = steps;
                _select = select;
            }

            public TItem Current { get; private set; } = default!;

            public ValueTask<bool> MoveNextAsync()
            {
                if (!_steps.MoveNext())
                {
                    return ValueTask.FromResult(false);
                }

                Current = _select(_steps.Current);

                return ValueTask.FromResult(true);
            }

            public ValueTask DisposeAsync()
            {
                _steps.Dispose();

                return ValueTask.CompletedTask;
            }
        }
    }
}
