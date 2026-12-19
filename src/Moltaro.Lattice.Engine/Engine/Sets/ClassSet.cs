using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Binding;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Sets;

// The entities of one entity type as objects of a .NET class, on the engine. It behaves as the
// contract of ILatticeSet<TEntity> says, as the set of the core does; it is the engine's own so that
// a read by key converts its key without boxing it and copies the root into the object through
// pooled scratch, without boxing a value of a field of the entity: a read allocates the returned
// object, with what is reachable from it, and nothing else, but for the form a record holds of an
// owned value or a collection, from which their objects are made. The constructors and the set accessors of
// the classes run after the read left the protection of reads (ClassCopier). A generated view uses
// the same stamped lookup as the view by name, with its handles bound before protection. A write takes the values of the object through the
// binding of the core, which checks them against the schema at every depth and takes a byte array of a
// field as the object holds it: the engine copies it once, into its own memory, while the write runs
// (EntityBinding.ValuesForWrite), since the application keeps the input of a write unchanged until the write
// completes (docs/decisions/mutation-commands.md, "Stable write inputs until completion").
internal sealed class ClassSet<TEntity> : ILatticeSet<TEntity>
    where TEntity : class
{
    private readonly SetOperations _operations;

    private readonly EntityBinding<TEntity> _binding;

    private readonly ClassCopier<TEntity> _copier;

    public ClassSet(SetOperations operations, EntityBinding<TEntity> binding)
    {
        _operations = operations;
        _binding = binding;
        _copier = new ClassCopier<TEntity>(binding, operations.Table.Layout);
    }

    public LatticeEntityType EntityType => _binding.EntityType;

    public LatticeUpdate CreateUpdate<TKey>(TKey key)
        where TKey : notnull =>
        _operations.CreateUpdate(key, _binding.Properties);

    public ILatticeIndex<TEntity> Index(string indexName) =>
        SetIndex<ClassCopy<TEntity>, TEntity>.Resolve(_operations, indexName, new ClassCopy<TEntity>(_copier));

    public TEntity? Get<TKey>(TKey key)
        where TKey : notnull =>
        TryGet(key, out var entity, out _) ? entity : null;

    public bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out TEntity entity)
        where TKey : notnull =>
        TryGet(key, out entity, out _);

    public bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out TEntity entity, out LatticeRevision revision)
        where TKey : notnull
    {
        entity = _operations.TryRead<TKey, ClassCopy<TEntity>, TEntity>(key, new ClassCopy<TEntity>(_copier), out revision);

        return entity is not null;
    }

    public bool TryView<TKey, TView, TResult>(TKey key, LatticeViewFunc<TView, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(viewer);

        return _operations.TryView(key, viewer, CallViewer<TView, TResult>,
            static (operations, callback) => (operations.BindView<TView, TEntity>(), callback), out result);
    }

    public bool TryView<TKey, TView, TState, TResult>(TKey key, TState state, LatticeViewFunc<TView, TState, TResult> viewer,
        [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(viewer);

        return _operations.TryView(key, (state, viewer), CallViewer<TView, TState, TResult>,
            static (operations, input) => (operations.BindView<TView, TEntity>(), input.state, input.viewer), out result);
    }

    private static TResult CallViewer<TView, TResult>(scoped LatticeRecordView record, (LatticeField[] Fields, LatticeViewFunc<TView, TResult> Viewer) call)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct =>
        call.Viewer(TView.Create(record, call.Fields));

    private static TResult CallViewer<TView, TState, TResult>(scoped LatticeRecordView record,
        (LatticeField[] Fields, TState State, LatticeViewFunc<TView, TState, TResult> Viewer) call)
        where TView : ILatticeEntityView<TView, TEntity>, allows ref struct =>
        call.Viewer(TView.Create(record, call.Fields), call.State);

    public IEnumerable<TEntity> Enumerate() =>
        _operations.Enumerate<ClassCopy<TEntity>, TEntity>(new ClassCopy<TEntity>(_copier));

    public ValueTask<LatticeWriteResult> InsertAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Insert, entity, default, cancellationToken);

    public ValueTask<LatticeWriteResult> InsertAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Insert, entity, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> ReplaceAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Replace, entity, default, cancellationToken);

    public ValueTask<LatticeWriteResult> ReplaceAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Replace, entity, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> UpsertAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Upsert, entity, default, cancellationToken);

    public ValueTask<LatticeWriteResult> UpsertAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Upsert, entity, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        DeleteEntity(entity, default, cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        DeleteEntity(entity, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync<TKey>(TKey key, CancellationToken cancellationToken = default)
        where TKey : notnull =>
        _operations.DeleteAsync(key, null, default, cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync<TKey>(TKey key, LatticeOperationId repeatOf, CancellationToken cancellationToken = default)
        where TKey : notnull =>
        _operations.DeleteAsync(key, null, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    // The arguments are checked first and the entity validated against the schema, its collections against
    // their bound included, before anything else can refuse the write.
    private ValueTask<LatticeWriteResult> Save(WriteKindEnum kind, TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entity);

        object?[] values;

        try
        {
            values = _binding.ValuesForWrite(entity);
            _operations.CheckCollectionBounds(values);
        }
        catch (LatticeException exception)
        {
            return ValueTask.FromException<LatticeWriteResult>(exception);
        }

        var key = KeyArgument.OfValues(_operations.Table, values);

        if (EntityType.Version is null)
        {
            return _operations.WriteAsync(kind, key, values, expected: null, keyWidths: null, repeatOf, cancellationToken);
        }

        ExpectedState? expected = kind == WriteKindEnum.Replace ? _binding.ExpectedVersion(entity) : null;
        return WriteBackAsync(_operations.WriteAsync(kind, key, values, expected, keyWidths: null, repeatOf, cancellationToken), entity);
    }

    // On an entity type with a version: once the write succeeded, the entity holds the version of the state it
    // made, or a repeat found; after a failure it holds what it held.
    private async ValueTask<LatticeWriteResult> WriteBackAsync(ValueTask<LatticeWriteResult> write, TEntity entity)
    {
        var result = await write.ConfigureAwait(false);
        _binding.SetVersion(entity, RevisionParts.OfWrite(result.Position));

        return result;
    }

    // An entity given to a delete expects its version, on an entity type with one; without, it is deleted by
    // its key.
    private ValueTask<LatticeWriteResult> DeleteEntity(TEntity entity, LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entity);

        var key = FieldValues.KeyOfEntity(EntityType, _binding.KeyValues(entity), nameof(entity));
        ExpectedState? expected = EntityType.Version is null ? null : _binding.ExpectedVersion(entity);
        return _operations.DeleteAsync(key, expected, repeatOf, cancellationToken);
    }
}
