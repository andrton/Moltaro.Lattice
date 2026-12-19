using Moltaro.Lattice.Access.Binding;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Access.Batches;

// A write batch under construction: the operations in the order they were added, each
// already checked against the schema, and its entity encoded by the engine to the root it
// writes (IWriteBatchExecutor), so that later edits of the caller's object are not part of the
// batch. The encoding is the caller's work, on its thread, outside every lock of the database.
//
// One caller builds the batch. Disposal drops its inputs and returns the reservation unless
// commit has already handed them to execution. Neither path keeps a root or a key in the
// builder. See docs/design/write-path.md, "A write batch".
//
// Memory. Every member is charged to the budget of the instance by an estimate, its encoded length,
// retained composite key and BatchInputCharge.PerMemberBytes, and the first one also by BatchInputCharge.PerBuilderBytes and by
// BatchInputCharge.PerUnitBytes, the base of the write unit the batch becomes; the
// estimate is reserved last, after every check of the addition and its snapshot, so a refusal for memory
// comes after every other refusal and changes nothing. The charge's finalizer covers an
// unsubmitted batch abandoned without disposal.
internal sealed class WriteBatch : ILatticeWriteBatch
{
    // The room of the operations when the first is added; it doubles when it is full.
    private const int FirstRoom = 4;

    private readonly LatticeSchema _schema;

    private readonly IWriteBatchExecutor _executor;

    private readonly BatchInputCharge _charge;

    // While building, the first Count operations are in addition order.
    private WriteBatchOperation[] _operations = [];

    // For the tests of the engine: the whole array of the operations, beyond Count as well.
    internal ReadOnlySpan<WriteBatchOperation> OperationArray => _operations;

    // The entities the batch already addresses, told apart as the schema compares their keys
    // (WriteBatchEntity). A key is normalized to the key type of its entity type before it is
    // added, so an integer key is one entity in whatever width it was given.
    // A null set marks the end of construction. Only submission transfers the charge.
    private HashSet<WriteBatchEntity>? _identities = [];
    private bool _submitted;
    private bool _hasUpdates;

    public WriteBatch(LatticeSchema schema, IWriteBatchExecutor executor)
    {
        _schema = schema;
        _executor = executor;
        _charge = new BatchInputCharge(executor);
    }

    public int Count { get; private set; }

    public void Dispose()
    {
        if (_identities is null)
        {
            return;
        }

        DetachInputs();
        _charge.Dispose();
    }

    private void DetachInputs()
    {
        _operations = [];
        _identities = null;
    }

    public void Insert<TEntity>(TEntity entity)
        where TEntity : class =>
        Save(WriteKindEnum.Insert, entity, null);

    public void Insert(LatticeRecord record) => Save(WriteKindEnum.Insert, record, null);

    public void Replace<TEntity>(TEntity entity)
        where TEntity : class =>
        Save(WriteKindEnum.Replace, entity, null);

    public void Replace(LatticeRecord record) => Save(WriteKindEnum.Replace, record, null);

    public void Upsert<TEntity>(TEntity entity)
        where TEntity : class =>
        Save(WriteKindEnum.Upsert, entity, null);

    public void Upsert(LatticeRecord record) => Save(WriteKindEnum.Upsert, record, null);

    // Without a version an entity given to a delete is deleted by its key; the database refuses to open a
    // schema with a version until a delete checks it (Storage.Roots.RootLayout.Compile).
    public void Delete<TEntity>(TEntity entity)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);

        var binding = EntityBinding<TEntity>.For(_schema);
        var key = FieldValues.KeyOfEntity(binding.EntityType, binding.KeyValues(entity), nameof(entity));
        Delete(binding.EntityType, key, null);
    }

    public void Delete(LatticeRecord record)
    {
        var entityType = EntityTypeOf(record);
        Delete(entityType, FieldValues.KeyOfEntity(entityType, record.Values, nameof(record)), null);
    }

    public void Delete<TEntity, TKey>(TKey key)
        where TEntity : class =>
        Delete(EntityBinding<TEntity>.For(_schema).EntityType, key!, null);

    public void Delete<TKey>(string entityName, TKey key)
        where TKey : notnull =>
        Delete(Resolve(entityName), key, null);

    public void Update(LatticeUpdate update) => AddUpdate(update, null);

    public void Update(LatticeUpdate update, LatticeRevision expectedRevision) => AddUpdate(update, expectedRevision);

    public ValueTask<LatticeWriteResult> CommitAsync(CancellationToken cancellationToken = default) =>
        Commit(default, cancellationToken);

    public ValueTask<LatticeWriteResult> CommitAsync(LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        Commit(LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    private void Save<TEntity>(WriteKindEnum kind, TEntity entity, LatticeRevision? expectedRevision)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);

        var binding = EntityBinding<TEntity>.For(_schema);
        Add(kind, binding.EntityType, binding.ValuesForWrite(entity), expectedRevision);
    }

    private void Save(WriteKindEnum kind, LatticeRecord record, LatticeRevision? expectedRevision)
    {
        var entityType = EntityTypeOf(record);
        Add(kind, entityType, record.ValuesForWrite(), expectedRevision);
    }

    private LatticeEntityType EntityTypeOf(LatticeRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!_schema.TryGetEntityType(record.EntityType.Name, out var entityType) || !ReferenceEquals(entityType, record.EntityType))
        {
            throw new ArgumentException($"The record is a '{record.EntityType.Name}' of another schema, not of this database.", nameof(record));
        }

        return entityType;
    }

    private void Add(WriteKindEnum kind, LatticeEntityType entityType, object?[] values, LatticeRevision? expectedRevision) =>
        Add(kind, entityType, FieldValues.KeyOfValues(entityType, values), values, expectedRevision);

    private void Delete(LatticeEntityType entityType, object key, LatticeRevision? expectedRevision) =>
        Add(WriteKindEnum.Delete, entityType, FieldValues.NormalizeKey(entityType, key), null, expectedRevision, FieldValues.KeyWidths(key));

    // Checked before anything is kept, and encoded before the operation is kept: a refused operation leaves
    // the batch as it was. The refusals come in this order: the validation of the entity by the core,
    // before Add (Save: a String or Binary value above its bound and every other check of the schema);
    // then a batch already submitted or disposed; then an operation for an entity the
    // batch already addresses; then, as the engine encodes the root (IWriteBatchExecutor.EncodeRoot), a
    // database that was closed, ObjectDisposedException, and a List above its bound; last the memory of
    // the instance for the estimate of the member (Reserve).
    private void Add(WriteKindEnum kind, LatticeEntityType entityType, object key, object?[]? values, LatticeRevision? expectedRevision, byte[]? keyWidths = null)
    {
        var entity = CheckIdentity(entityType, key);
        var root = _executor.EncodeRoot(entityType, values);
        var references = values is null ? null : ReferenceWidths.OfRoot(entityType, values);
        Reserve(checked(root.Length + (references?.Length ?? 0)), key);
        Keep(entity, new WriteBatchOperation(kind, entityType, key, expectedRevision, root, InputWidths: keyWidths ?? references));
    }

    private void AddUpdate(LatticeUpdate update, LatticeRevision? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(update);
        update.ThrowIfSubmitted();
        if (!ReferenceEquals(update.Database, _executor))
        {
            throw new ArgumentException("The update belongs to another database instance.", nameof(update));
        }

        update.ThrowIfEmpty();
        var input = update.ValidateContent();
        var entityType = update.EntityType;
        var key = update.Key;
        var entity = CheckIdentity(entityType, key);
        var length = _executor.CheckUpdate(entityType, input);
        Reserve(length, key);
        Keep(entity, new WriteBatchOperation(WriteKindEnum.Update, entityType, key, expectedRevision, default, input, input.KeyWidths));
        _hasUpdates = true;
        update.Consume();
    }

    // The last step of an addition, once its checks are made and its snapshot is built: room for one more
    // member, then the estimate of the member, its encoded length, key and PerMemberBytes, with PerBuilderBytes
    // and PerUnitBytes for the first, in the budget of the instance. WriteRejected with Memory when the instance cannot hold
    // it, ObjectDisposedException when the database closed meanwhile; the member is not kept then, and the
    // snapshot is the collector's.
    private void Reserve(long length, object key)
    {
        // Finish any fallible allocation before the reservation and before changing either builder.
        if (Count == _operations.Length)
        {
            Array.Resize(ref _operations, Math.Max(FirstRoom, 2 * _operations.Length));
        }

        _identities!.EnsureCapacity(Count + 1);

        var overhead = Count == 0 ? BatchInputCharge.PerBuilderBytes + BatchInputCharge.UnitBytes(1) : BatchInputCharge.PerMemberBytes;
        var estimate = checked(length + overhead + BatchInputCharge.CompositeBytes(key));
        if (!_charge.TryAdd(estimate))
        {
            ObjectDisposedException.ThrowIf(_executor.IsClosed, _executor);
            throw new LatticeException(LatticeErrorEnum.WriteRejected, "The write needs more memory than the instance can hold.")
            {
                Limit = LatticeLimitEnum.Memory,
            };
        }
    }

    private WriteBatchEntity CheckIdentity(LatticeEntityType entityType, object key)
    {
        ThrowIfSubmitted();
        ObjectDisposedException.ThrowIf(_identities is null, this);
        var entity = new WriteBatchEntity(entityType, key);
        if (_identities.Contains(entity))
        {
            throw new ArgumentException(
                $"The batch already has an operation for {entityType.Name} '{key}'. A batch takes one operation per entity.");
        }

        return entity;
    }

    private void Keep(WriteBatchEntity entity, WriteBatchOperation operation)
    {
        _identities!.Add(entity);
        _operations[Count] = operation;
        Count++;
    }

    private LatticeEntityType Resolve(string entityName)
    {
        ArgumentException.ThrowIfNullOrEmpty(entityName);

        return _schema.TryGetEntityType(entityName, out var entityType)
            ? entityType
            : throw new LatticeException(LatticeErrorEnum.BindingFailed, $"The schema has no entity type '{entityName}'.");
    }

    // What the caller can know from its own arguments is thrown here; what the database decides comes
    // through the task.
    // The charge of the batch passes to its execution: it is returned when the execution ends, whatever
    // it ends with, unless the execution returned or took it before (IWriteBatchExecutor.ExecuteAsync).
    private ValueTask<LatticeWriteResult> Commit(LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        ThrowIfSubmitted();
        if (_identities is null)
        {
            return ValueTask.FromException<LatticeWriteResult>(new ObjectDisposedException(nameof(WriteBatch)));
        }

        if (Count == 0)
        {
            throw new InvalidOperationException("The batch is empty; there is nothing to commit.");
        }

        _submitted = true;
        var operations = new ArraySegment<WriteBatchOperation>(_operations, 0, Count);
        DetachInputs();

        ValueTask<LatticeWriteResult> result;
        try
        {
            result = _executor.ExecuteAsync(operations, _charge, repeatOf, cancellationToken);
        }
        catch
        {
            _charge.Dispose();
            throw;
        }

        if (_hasUpdates)
        {
            var completion = result.AsTask();
            foreach (var operation in operations)
            {
                operation.Update?.Outcome.Attach(completion);
            }

            result = new ValueTask<LatticeWriteResult>(completion);
        }

        return ReturnChargeAfterAsync(result, _charge);
    }

    private static async ValueTask<LatticeWriteResult> ReturnChargeAfterAsync(ValueTask<LatticeWriteResult> result, BatchInputCharge charge)
    {
        try
        {
            return await result.ConfigureAwait(false);
        }
        finally
        {
            charge.Dispose();
        }
    }

    private void ThrowIfSubmitted()
    {
        if (_submitted)
        {
            throw new InvalidOperationException("The batch has already been submitted. Build a new batch.");
        }
    }
}
