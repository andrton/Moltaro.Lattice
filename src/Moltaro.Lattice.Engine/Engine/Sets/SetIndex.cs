using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Sets;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Sets;

// One declared index of a set, on the engine, for either copy: an object of a class (ClassCopy) or a
// record (RecordCopy), as ILatticeIndex<TEntity> says. It is resolved from the schema by its name, once
// for the object, and holds its place among the declared ones: each search takes the secondary index of the load
// it begins in from the table (Indexes.SecondaryIndex), so the object stays usable when a child loads again.
//
// A key is checked against the index before anything is searched (Access.Sets.IndexCriteria): a key the
// index cannot serve is ArgumentException, and the default of IndexKey is no key. A search is a walk of the
// index by the leading values of the key and a range on the next field, in the index order or its exact
// reverse, a step at a time (Entities.EntityTable.TrySearch); nothing is answered by reading every entity
// instead. Find(key) is lazy, one object that is its result and its first enumerator, and every enumerator
// it gives is a search of its own (IndexMatches); Find(key, options) runs the search to its end, with the
// search on its stack (IndexSearch): it skips the matches of its Offset, takes at most its Limit, and asks
// once more whether a match follows (HasMore), and it holds its answer against the memory limit of a read
// once the search remembers more than one step. Both answer at once, from what this node has.
//
// It holds no state that changes and keeps nothing of a search, so it is safe to keep and to share
// between threads, and the database holds no reference to it.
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

    public LatticeIndexCondition<TEntity> Condition(IndexKey key) =>
        throw ConditionsNotImplemented();

    public IEnumerable<TEntity> Find(IndexKey key) =>
        new IndexMatches<TCopy, TEntity>(_operations, _place, IndexCriteria.Prepare(Definition, key), _prototype);

    // The entities of the key the options ask for, a step of the search at a time, each built outside the
    // protection of reads. With a Limit reached, one look more says whether a match follows.
    public LatticeFindResult<TEntity> Find(IndexKey key, LatticeFindOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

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

            // The list grows as List<T> grows it, to 4 and then by doubling, but here, so that its growth counts
            // against the memory limit before it is made (docs/decisions/queries.md, Q07.1.1, "check before
            // growing workspace"); Add then never grows it.
            if (items.Count == items.Capacity)
            {
                var capacity = items.Capacity == 0 ? 4 : (int)Math.Min(2L * items.Capacity, Array.MaxLength);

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

    public IEnumerable<TEntity> Find(IndexKey key, params ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions) =>
        throw ConditionsNotImplemented();

    public LatticeFindResult<TEntity> Find(IndexKey key, LatticeFindOptions options, params ReadOnlySpan<LatticeIndexCondition<TEntity>> conditions) =>
        throw ConditionsNotImplemented();

    public TEntity? Get(IndexKey key) =>
        TryGet(key, out var entity, out _) ? entity : null;

    public bool TryGet(IndexKey key, [MaybeNullWhen(false)] out TEntity entity) =>
        TryGet(key, out entity, out _);

    public bool TryGet(IndexKey key, [MaybeNullWhen(false)] out TEntity entity, out LatticeRevision revision) =>
        throw UniqueReadNotImplemented();

    public bool TryView<TView, TResult>(IndexKey key, LatticeViewFunc<TView, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct =>
        throw UniqueReadNotImplemented();

    public bool TryView<TView, TState, TResult>(IndexKey key, TState state, LatticeViewFunc<TView, TState, TResult> viewer,
        [MaybeNullWhen(false)] out TResult result)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct =>
        throw UniqueReadNotImplemented();

    private static NotSupportedException ConditionsNotImplemented() =>
        new("A search over several indexes is not implemented yet.");

    private static NotSupportedException UniqueReadNotImplemented() =>
        new("A read by the full key of a unique index is not implemented yet.");
}
