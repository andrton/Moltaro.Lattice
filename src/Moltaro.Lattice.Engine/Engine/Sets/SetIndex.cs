using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Sets;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Sets;

// One declared index of a set, for either copy: an object of a class (ClassCopy) or a record (RecordCopy).
// Every key is checked against the index before anything is searched (Access.Sets.IndexCriteria). It holds the
// place of the index among the declared ones and no state that changes, so threads share it, and it stays usable
// when a child loads again: each search takes the index of the load it begins in. How a search walks is said in
// docs/design/ordered-index.md, "How a range is walked".
internal sealed class SetIndex<TCopy, TEntity> : ILatticeIndex<TEntity>
    where TCopy : struct, IRootCopy<TEntity>
    where TEntity : class
{
    private readonly SetOperations _operations;

    // Where the table keeps the index (EntityTable.Indexes).
    private readonly int _place;

    private readonly TCopy _prototype;

    private SetIndex(SetOperations operations, LatticeIndex definition, TCopy prototype)
    {
        _operations = operations;
        _prototype = prototype;
        _place = operations.Table.PlaceOf(definition);
        Definition = definition;
    }

    public LatticeIndex Definition { get; }

    // The index of the name the entity type of the set declares, with the copy the set makes of a root;
    // BindingFailed when it declares none of that name: there is no search without an index.
    public static SetIndex<TCopy, TEntity> Resolve(SetOperations operations, string indexName, TCopy prototype)
    {
        ArgumentException.ThrowIfNullOrEmpty(indexName);

        var entityType = operations.Table.EntityType;

        return entityType.TryGetIndex(indexName, out var definition)
            ? new SetIndex<TCopy, TEntity>(operations, definition, prototype)
            : throw new LatticeException(
                LatticeErrorEnum.BindingFailed,
                $"Entity type '{entityType.Name}' declares no index '{indexName}'. Declare it in the schema; nothing is searched without an index.");
    }

    public LatticeIndexCondition<TEntity> Condition(IndexKey key)
    {
        _ = IndexCriteria.Prepare(Definition, key);

        throw ConditionsNotImplemented();
    }

    public IEnumerable<TEntity> Find(IndexKey key) =>
        key.HasSet
            ? FindByValues(key)
            : new IndexMatches<TCopy, TEntity>(_operations, _place, IndexCriteria.Prepare(Definition, key), _prototype);

    // The entities of the key the options ask for, a step of the search at a time, each built outside the
    // protection of reads. With a Limit reached, one look more says whether a match follows.
    public LatticeFindResult<TEntity> Find(IndexKey key, LatticeFindOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (key.HasSet)
        {
            return FindByValues(key, options);
        }

        var bound = IndexCriteria.Prepare(Definition, key);
        var search = _operations.StartSearch(_place, bound, options.Reverse, options.Offset, out var index);
        var items = new List<TEntity>();
        var hasMore = false;

        while (options.Limit is not { } limit || items.Count < limit)
        {
            var found = _operations.Next<TCopy, TEntity>(ref search, index, bound, _prototype);

            if (found is null)
            {
                break;
            }

            if (items.Count == items.Capacity)
            {
                var capacity = SetOperations.GrownCapacity(items.Capacity);

                _operations.Hold(ref search, index, (long)(capacity - items.Capacity) * IntPtr.Size, default);
                items.Capacity = capacity;
            }

            items.Add(found);
        }

        if (options.Limit is { } most && items.Count == most)
        {
            hasMore = _operations.HasMore(ref search, index, bound, default);
        }

        return new LatticeFindResult<TEntity>(items, hasMore);
    }

    public IEnumerable<TEntity> Find(IndexKey key, params ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions)
    {
        if (conditions.IsEmpty)
        {
            return Find(key);
        }

        _ = IndexCriteria.Prepare(Definition, key);
        ThrowIfAnyIsNull(conditions);

        throw ConditionsNotImplemented();
    }

    public LatticeFindResult<TEntity> Find(IndexKey key, LatticeFindOptions options, params ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions)
    {
        if (conditions.IsEmpty)
        {
            return Find(key, options);
        }

        ArgumentNullException.ThrowIfNull(options);
        _ = IndexCriteria.Prepare(Definition, key);
        ThrowIfAnyIsNull(conditions);

        throw ConditionsNotImplemented();
    }

    public TEntity? Get(IndexKey key) =>
        TryGet(key, out var entity, out _) ? entity : null;

    public bool TryGet(IndexKey key, [MaybeNullWhen(false)] out TEntity entity) =>
        TryGet(key, out entity, out _);

    public bool TryGet(IndexKey key, [MaybeNullWhen(false)] out TEntity entity, out LatticeRevision revision)
    {
        entity = _operations.TryReadOwner<TCopy, TEntity>(_place, IndexCriteria.PrepareUnique(Definition, key), _prototype, out revision);

        return entity is not null;
    }

    public bool TryView<TView, TResult>(IndexKey key, LatticeViewFunc<TView, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var bound = IndexCriteria.PrepareUnique(Definition, key);

        return _operations.TryViewOwner(_place, bound, (_operations.BindView<TView, TEntity>(), viewer), ViewerCall<TEntity>.Run<TView, TResult>, out result);
    }

    public bool TryView<TView, TState, TResult>(IndexKey key, TState state, LatticeViewFunc<TView, TState, TResult> viewer,
        [MaybeNullWhen(false)] out TResult result)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(viewer);
        var bound = IndexCriteria.PrepareUnique(Definition, key);

        return _operations.TryViewOwner(_place, bound, (_operations.BindView<TView, TEntity>(), state, viewer), ViewerCall<TEntity>.RunWithState<TView, TState, TResult>, out result);
    }

    // The two forms of Find for a key with a set of values. Not inlined: the frame of an ordinary search would hold the
    // state of this one, and every search would zero it (JIT listing of Find: 560 bytes in place of 232).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private MatchesByValues<TCopy, TEntity> FindByValues(in IndexKey key) =>
        new(_operations, _place, key, _prototype);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private LatticeFindResult<TEntity> FindByValues(in IndexKey key, LatticeFindOptions options)
    {
        var search = new SearchByValues(_operations, _place, key);
        var items = new List<TEntity>();
        var hasMore = false;

        search.Start(options.Reverse, options.Offset);

        while (options.Limit is not { } limit || items.Count < limit)
        {
            var found = search.Next<TCopy, TEntity>(_prototype);

            if (found is null)
            {
                break;
            }

            if (items.Count == items.Capacity)
            {
                var capacity = SetOperations.GrownCapacity(items.Capacity);

                search.Hold((long)(capacity - items.Capacity) * IntPtr.Size);
                items.Capacity = capacity;
            }

            items.Add(found);
        }

        if (options.Limit is { } most && items.Count == most)
        {
            hasMore = search.HasMore();
        }

        return new LatticeFindResult<TEntity>(items, hasMore);
    }

    private static void ThrowIfAnyIsNull(ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions)
    {
        foreach (var condition in conditions)
        {
            if (condition is null)
            {
                throw new ArgumentException("A condition of a search is null; make one with Condition of an index.", nameof(conditions));
            }
        }
    }

    private static NotSupportedException ConditionsNotImplemented() =>
        new("A search over several indexes is not implemented yet.");
}
