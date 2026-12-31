using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Binding;
using Moltaro.Lattice.Access.Updates;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Access.Views;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Sets;

// The set operations for one entity type. Owned reads, enumeration, searches and writes are shared
// by the set of a class and the set by name. A protected read also uses the
// table to run its callback over a resident root. A write goes to the write coordinator
// on a master and to the master on a child
// (Child.Forwarding.Forwarder). That submission is where a master and a child part: the one place a
// set takes another way on each, while everything else here is the same for both. One of these for each
// entity type of an open database, shared by its sets.
//
// The table is that of the load the database serves. A child that loads again replaces it (Serve), and a read that meets
// the end of a load waits here for the next one, above the table and holding nothing of it.
internal sealed class SetOperations : IUpdateExecutor
{
    private readonly EngineDatabase _database;

    // The writes of a master; null on a child, whose writes go to its master through the forwarder; one of the two is set.
    private readonly WriteCoordinator? _writes;

    private readonly Forwarder? _forwarder;

    // The read settings shared by the enumerations and searches of this entity type.
    private readonly ReadSettings _reads;

    private readonly ReloadWaits _reloads;

    private EntityTable _table;

    // Whether the entity type is stored with a List at any depth, whose bound a write is checked against
    // before it is submitted (RootValues.CheckCollectionBounds).
    private readonly bool _checksCollections;

    public SetOperations(EngineDatabase database, EntityTable table, WriteCoordinator? writes, Forwarder? forwarder, ReadSettings reads, ReloadWaits reloads)
    {
        _database = database;
        _table = table;
        _writes = writes;
        _forwarder = forwarder;
        _reads = reads;
        _reloads = reloads;
        _checksCollections = table.Layout.Structure.HoldsCollections;
    }

    // The table of the load served last. Between two loads it is that of the load that has ended, which still says how the
    // entities of the type are laid out and refuses every read.
    public EntityTable Table => _table;

    // The table of the next load of the same schema, before the lifecycle says that it is served: a read that finds the
    // instance Ready again finds this table.
    public void Serve(EntityTable table) => Volatile.Write(ref _table, table);

    public LatticeUpdate CreateUpdate<TKey>(TKey key, IReadOnlyList<BoundProperty>? fields = null)
        where TKey : notnull
    {
        var normalized = FieldValues.NormalizeKey(Table.EntityType, key);
        _database.ThrowIfNotOpen();
        return new LatticeUpdate(Table.EntityType, normalized, FieldValues.KeyWidths(key), _database, this, fields);
    }

    public ValueTask<LatticeWriteResult> ExecuteUpdateAsync(object key, UpdateInput update, ExpectedState? expected,
        LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        RootValues.BindUpdate(Table.Layout, update);
        var normalized = KeyArgument.OfNormalized(Table, key);
        return _forwarder is null
            ? _writes!.SubmitUpdateAsync(Table, normalized, update, expected, update.KeyWidths, repeatOf, cancellationToken)
            : ForwardAsync(WriteKindEnum.Update, normalized, values: null, update, expected, update.KeyWidths, repeatOf, cancellationToken);
    }

    // Resolve the lookup shape before entering protection, binding a view or returning a task.
    // The scalar path keeps its compact EntityKey. A composite read needs only the supplied
    // immutable PrimaryKey, even when some integers were given at another width.
    public TResult? TryRead<TKey, TCopy, TResult>(in TKey key, TCopy copy, out LatticeRevision revision)
        where TKey : notnull
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        // Taken once: the key, its hash and the lookup belong to one table.
        var table = Table;

        return table.Keys.KeyKind == KeyKindEnum.Composite
            ? Read<PrimaryKey, TCopy, TResult>(table, KeyArgument.Composite(table, key), copy, out revision)
            : Read<EntityKey, TCopy, TResult>(table, KeyArgument.Of(table, key), copy, out revision);
    }

    // The same by the full key of the unique index at the place among the declared ones, bound to its fields
    // (Access.Sets.IndexCriteria.PrepareUnique).
    [SkipLocalsInit]
    public TResult? TryReadOwner<TCopy, TResult>(int place, in IndexKey key, TCopy copy, out LatticeRevision revision)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        var table = Table;
        Span<byte> scratch = stackalloc byte[SearchKey.ScratchBytes];

        return Read<UniqueKey, TCopy, TResult>(table, new UniqueKey(place, new SearchKey(table.Indexes[place].Layout, key, default, scratch)), copy, out revision);
    }

    // Copy inside protection and build outside it only when the entity exists.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TResult? Read<TLookup, TCopy, TResult>(EntityTable table, in TLookup key, TCopy copy, out LatticeRevision revision)
        where TLookup : struct, allows ref struct
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        try
        {
            var outcome = table.TryRead<TLookup, TCopy, TResult>(key, ref copy, out revision);

            if (outcome == ReadOutcomeEnum.Found)
            {
                return copy.Build();
            }

            return outcome == ReadOutcomeEnum.NotFound ? null : ReadNextLoad<TLookup, TCopy, TResult>(key, copy, out revision);
        }
        finally
        {
            copy.Return();
        }
    }

    // A read whose load has ended waits for the next one and reads that. Another reload can begin before the read gets to
    // it, and it then waits for that one. The key and its hash hold for every load: all of them have the schema and the seed
    // of the instance. Kept out of the read, of which it takes no part in ordinary use.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TResult? ReadNextLoad<TLookup, TCopy, TResult>(in TLookup key, TCopy copy, out LatticeRevision revision)
        where TLookup : struct, allows ref struct
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        try
        {
            while (true)
            {
                _reloads.Wait();
                var outcome = Table.TryRead<TLookup, TCopy, TResult>(key, ref copy, out revision);

                if (outcome != ReadOutcomeEnum.LoadEnded)
                {
                    return outcome == ReadOutcomeEnum.Found ? copy.Build() : null;
                }
            }
        }
        finally
        {
            copy.Return();
        }
    }

    // The view by name takes its fields by their names as it reads them and has none to bind.
    public LatticeField[] BindView<TView, TEntity>()
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct
        where TEntity : class
    {
        if (typeof(TView) == typeof(LatticeRecordView))
        {
            return [];
        }

        var table = Table;

        return ViewBinding<TView, TEntity>.For(table.EntityType, table, static table => table.CheckViewAvailability());
    }

    public bool TryView<TKey, TState, TResult>(in TKey key, TState state, LatticeViewFunc<LatticeRecordView, TState, TResult> viewer,
        [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull =>
        TryView(key, state, viewer, static (_, input) => input, out result);

    public bool TryView<TKey, TInput, TState, TResult>(in TKey key, TInput input, LatticeViewFunc<LatticeRecordView, TState, TResult> viewer,
        Func<SetOperations, TInput, TState> prepare, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull
    {
        var table = Table;

        return table.Keys.KeyKind == KeyKindEnum.Composite
            ? View(table, KeyArgument.Composite(table, key), prepare(this, input), viewer, out result)
            : View(table, KeyArgument.Of(table, key), prepare(this, input), viewer, out result);
    }

    // The same by the full key of a unique index, as TryReadOwner takes it.
    [SkipLocalsInit]
    public bool TryViewOwner<TState, TResult>(int place, in IndexKey key, TState state, LatticeViewFunc<LatticeRecordView, TState, TResult> viewer,
        [MaybeNullWhen(false)] out TResult result)
    {
        var table = Table;
        Span<byte> scratch = stackalloc byte[SearchKey.ScratchBytes];

        return View(table, new UniqueKey(place, new SearchKey(table.Indexes[place].Layout, key, default, scratch)), state, viewer, out result);
    }

    private bool View<TLookup, TState, TResult>(EntityTable table, in TLookup key, TState state,
        LatticeViewFunc<LatticeRecordView, TState, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TLookup : struct, allows ref struct
    {
        var outcome = table.TryView(key, state, viewer, out result!);

        return outcome == ReadOutcomeEnum.Found || (outcome == ReadOutcomeEnum.LoadEnded && ViewNextLoad(key, state, viewer, out result));
    }

    // As ReadNextLoad. The callback has not run.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ViewNextLoad<TLookup, TState, TResult>(in TLookup key, TState state,
        LatticeViewFunc<LatticeRecordView, TState, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TLookup : struct, allows ref struct
    {
        while (true)
        {
            _reloads.Wait();
            var outcome = Table.TryView(key, state, viewer, out result!);

            if (outcome != ReadOutcomeEnum.LoadEnded)
            {
                return outcome == ReadOutcomeEnum.Found;
            }
        }
    }

    // The lazy enumeration of EntityTable.TryReadNext (Enumeration), a new copy for every item, each
    // built outside the protection of reads before it is returned.
    public IEnumerable<TResult> Enumerate<TCopy, TResult>(TCopy prototype)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class =>
        new Enumeration<TCopy, TResult>(this, prototype);

    // A new enumeration pass with the database's read limits.
    public EntityPass StartPass() => TableForManySteps().StartPass(_reads);

    // A forward search for a lazy Find through the index at the place among the declared ones, with the database's read
    // limits. The search keeps the index it is given here: it ends with the load of that index.
    public IndexSearch StartSearch(int place, in IndexKey key, out SecondaryIndex index)
    {
        index = TableForManySteps().Indexes[place];

        return new IndexSearch(_reads, index, key);
    }

    // The same for Find with options, in the chosen direction, skipping Offset matches.
    public IndexSearch StartSearch(int place, in IndexKey key, bool reverse, int offset, out SecondaryIndex index)
    {
        index = TableForManySteps().Indexes[place];

        return new IndexSearch(_reads, index, key, reverse, offset);
    }

    // A search through the index at the place by a key with a set or with conditions, not begun. ArgumentException for a key
    // the index cannot serve, then for a condition that is null or not of this entity type.
    public SearchByKeys PrepareSearch<TEntity>(int place, in IndexKey key, ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions)
        where TEntity : class
    {
        var keys = IndexKeys.Of(Table.Indexes[place].Layout, key);

        return new SearchByKeys(this, place, keys, SearchCondition.Of(this, conditions));
    }

    // The read limits of the database, for a search that begins in a table it took (TableForManySteps).
    public ReadSettings Reads => _reads;

    // For a read of many steps, which belongs to one load from its beginning: the table served now, after a wait for it
    // while the child loads again. Taken once for a read, with every index the read uses.
    public EntityTable TableForManySteps()
    {
        _reloads.Wait();

        return Table;
    }

    // The next item of the pass, built from its copy outside the protection of reads and only then
    // committed to the pass, so that an item whose build throws is not taken as returned; null at the
    // end. The token of an asynchronous enumeration is honored inside the
    // step (EntityTable.TryReadNext); the synchronous one gives none.
    public TResult? Next<TCopy, TResult>(EntityPass pass, TCopy copy, CancellationToken cancellationToken = default)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        try
        {
            if (!Table.TryReadNext<TCopy, TResult>(pass, ref copy, cancellationToken))
            {
                return null;
            }

            var result = copy.Build();

            pass.Commit();

            return result;
        }
        finally
        {
            copy.Return();
        }
    }

    // The next entity of a search through the index, for the key bound to it, as Next takes the next of
    // an enumeration: built from its copy outside the protection of reads. The step gives the place past the
    // entity, which the search takes only once the entity is built, so that a build that throws leaves the
    // search before that entity and the next step reads it again, while what the step spent of the read
    // limits and a failure it recorded stay; null at the end
    // (Entities.IndexSearch).
    public TResult? Next<TCopy, TResult>(ref IndexSearch search, SecondaryIndex index, in IndexKey key, TCopy copy, CancellationToken cancellationToken = default)
        where TCopy : struct, IRootCopy<TResult>
        where TResult : class
    {
        try
        {
            if (!Table.TrySearch<TCopy, TResult>(index, key, ref search, ref copy, out var sequence, out var next, cancellationToken))
            {
                return null;
            }

            var result = copy.Build();

            search.Commit(next, sequence);

            return result;
        }
        finally
        {
            copy.Return();
        }
    }

    // For Find with options once it has returned its Limit: whether a match follows where the search stands
    // (Entities.EntityTable.SearchHasMore).
    public bool HasMore(ref IndexSearch search, SecondaryIndex index, in IndexKey key, CancellationToken cancellationToken) =>
        Table.SearchHasMore(index, key, ref search, cancellationToken);

    // The same for a search with conditions.
    public bool HasMore(ref IndexSearch search, SecondaryIndex index, in IndexKey key, SearchCondition[] conditions, CancellationToken cancellationToken) =>
        Table.SearchHasMore(index, key, ref search, conditions, cancellationToken);

    // The capacity to which Find with options grows its full list, as List<T> grows it, to 4 and then by doubling. The
    // search grows the list, so that the growth counts against the memory limit before it is made (Hold;
    // docs/decisions/queries.md, Q07.1.1, "check before growing workspace"); Add then never grows it. Inlined into the
    // search, over whose inline budget it would be a call.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GrownCapacity(int capacity) =>
        capacity == 0 ? 4 : (int)Math.Min(2L * capacity, Array.MaxLength);

    // For Find with options, which holds its answer until it returns: what its result holds grows by the bytes given,
    // which counts, once the search has a WalkProgress, against the memory limit of a read with what the
    // search remembers; before that, an answer of one entity whose step saw the end and that passed over no
    // match by Offset, nothing of it counts, as a read by key does not, and nothing is counted without a
    // memory limit. Over the limit the search fails with ReadLimitExceeded and lets go of what it remembers.
    // The check looks at the token first, as every look at a limit does (Entities.ReadLimits), so that a
    // cancellation is reported before the limit is, also one the code of the application made while it built
    // the entity just added.
    public void Hold(ref IndexSearch search, SecondaryIndex index, long bytes, CancellationToken cancellationToken)
    {
        if (search.Progress is not { } progress || !search.Limits.LimitsMemory)
        {
            return;
        }

        progress.Hold(bytes);
        search.CheckMemory(progress.Bytes + progress.Held, cancellationToken, Table.EntityType.Name, index.Definition.Name);
    }

    // Refuses a collection above its bound among the values a write took, with ValidationFailed
    // (RootValues.CheckCollectionBounds), for a set that validates them: before the write is submitted, and so
    // before its conditions, as the set refuses what the validation of the core refuses.
    public void CheckCollectionBounds(object?[] values)
    {
        if (_checksCollections)
        {
            RootValues.CheckCollectionBounds(Table.Layout, values);
        }
    }

    public ValueTask<LatticeWriteResult> DeleteAsync<TKey>(TKey key, ExpectedState? expected, LatticeOperationId repeatOf,
        CancellationToken cancellationToken) where TKey : notnull =>
        WriteAsync(WriteKindEnum.Delete, KeyArgument.Of(Table, key), null, expected, FieldValues.KeyWidths(key), repeatOf, cancellationToken);

    // A write under the ID of the write it repeats, or a new one for the default value.
    public ValueTask<LatticeWriteResult> WriteAsync(WriteKindEnum kind, EntityKey key, object?[]? values, ExpectedState? expected,
        byte[]? keyWidths, LatticeOperationId repeatOf, CancellationToken cancellationToken) =>
        _forwarder is null
            ? _writes!.SubmitAsync(Table, kind, key, values, expected, keyWidths, repeatOf, cancellationToken)
            : ForwardAsync(kind, key, values, update: null, expected, keyWidths, repeatOf, cancellationToken);

    private ValueTask<LatticeWriteResult> ForwardAsync(WriteKindEnum kind, EntityKey key, object?[]? values, UpdateInput? update,
        ExpectedState? expected, byte[]? keyWidths, LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = _database.OperationId(repeatOf);
            return _forwarder!.WriteAsync(Table, kind, key, values, update, expected, id, keyWidths, cancellationToken);
        }
        catch (Exception failure)
        {
            return ValueTask.FromException<LatticeWriteResult>(failure);
        }
    }
}
