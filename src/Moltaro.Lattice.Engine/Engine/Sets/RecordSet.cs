using System.Diagnostics.CodeAnalysis;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Values;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Engine.Sets;

// The entities of one entity type by name. An ordinary read returns an owned record and allocates
// only what it returns. A protected view runs the synchronous viewer inside the root's epoch
// (docs/design/arena-protocol.md, "Protected views"). Keys use the same conversion as ClassSet
// and accepted scalar keys need no box (KeyArgument). A write takes the byte arrays of the fields of a record
// as the record holds them, and the engine copies each once, into its own memory, while the write runs
// (LatticeRecord.ValuesForWrite), since the application keeps the input of a write unchanged until the write
// completes (docs/decisions/mutation-commands.md, "Stable write inputs until completion").
internal sealed class RecordSet : ILatticeSet
{
    private readonly SetOperations _operations;

    public RecordSet(SetOperations operations)
    {
        _operations = operations;
    }

    public LatticeEntityType EntityType => _operations.Table.EntityType;

    public LatticeUpdate CreateUpdate<TKey>(TKey key)
        where TKey : notnull =>
        _operations.CreateUpdate(key);

    public ILatticeIndex<LatticeRecord> Index(string indexName) =>
        SetIndex<RecordCopy, LatticeRecord>.Resolve(_operations, indexName, new RecordCopy(EntityType));

    public LatticeRecord? Get<TKey>(TKey key)
        where TKey : notnull =>
        TryGet(key, out var record, out _) ? record : null;

    public bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out LatticeRecord record)
        where TKey : notnull =>
        TryGet(key, out record, out _);

    public bool TryGet<TKey>(TKey key, [MaybeNullWhen(false)] out LatticeRecord record, out LatticeRevision revision)
        where TKey : notnull
    {
        record = _operations.TryRead<TKey, RecordCopy, LatticeRecord>(key, new RecordCopy(EntityType), out revision);

        return record is not null;
    }

    public bool TryView<TKey, TResult>(TKey key, LatticeViewFunc<LatticeRecordView, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(viewer);
        return _operations.TryView(key, viewer, CallViewer, out result);
    }

    public bool TryView<TKey, TState, TResult>(TKey key, TState state, LatticeViewFunc<LatticeRecordView, TState, TResult> viewer, [MaybeNullWhen(false)] out TResult result)
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(viewer);
        return _operations.TryView(key, state, viewer, out result);
    }

    private static TResult CallViewer<TResult>(scoped LatticeRecordView view, LatticeViewFunc<LatticeRecordView, TResult> viewer) =>
        viewer(view);

    public IEnumerable<LatticeRecord> Enumerate() =>
        _operations.Enumerate<RecordCopy, LatticeRecord>(new RecordCopy(EntityType));

    public ValueTask<LatticeWriteResult> InsertAsync(LatticeRecord record, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Insert, record, default, cancellationToken);

    public ValueTask<LatticeWriteResult> InsertAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Insert, record, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> ReplaceAsync(LatticeRecord record, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Replace, record, default, cancellationToken);

    public ValueTask<LatticeWriteResult> ReplaceAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Replace, record, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> UpsertAsync(LatticeRecord record, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Upsert, record, default, cancellationToken);

    public ValueTask<LatticeWriteResult> UpsertAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        Save(WriteKindEnum.Upsert, record, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync(LatticeRecord record, CancellationToken cancellationToken = default) =>
        DeleteRecord(record, default, cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        DeleteRecord(record, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync<TKey>(TKey key, CancellationToken cancellationToken = default)
        where TKey : notnull =>
        _operations.DeleteAsync(key, null, default, cancellationToken);

    public ValueTask<LatticeWriteResult> DeleteAsync<TKey>(TKey key, LatticeOperationId repeatOf, CancellationToken cancellationToken = default)
        where TKey : notnull =>
        _operations.DeleteAsync(key, null, LatticeOperationId.ForRepeat(repeatOf), cancellationToken);

    // The arguments are checked first and the record validated against the schema, its collections against
    // their bound included, before anything else can refuse the write.
    private ValueTask<LatticeWriteResult> Save(WriteKindEnum kind, LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        CheckEntityType(record);

        object?[] values;

        try
        {
            values = record.ValuesForWrite();
            _operations.CheckCollectionBounds(values);
        }
        catch (LatticeException exception)
        {
            return ValueTask.FromException<LatticeWriteResult>(exception);
        }

        return _operations.WriteAsync(kind, KeyArgument.OfValues(_operations.Table, values), values, expectedRevision: null, keyWidths: null, repeatOf, cancellationToken);
    }

    // Without a version a record given to a delete is deleted by its key; the database refuses to open a
    // schema with a version until a delete checks it (Storage.Roots.RootLayout.Compile).
    private ValueTask<LatticeWriteResult> DeleteRecord(LatticeRecord record, LatticeOperationId repeatOf, CancellationToken cancellationToken)
    {
        CheckEntityType(record);

        var key = FieldValues.KeyOfEntity(EntityType, record.Values, nameof(record));
        return _operations.DeleteAsync(key, null, repeatOf, cancellationToken);
    }

    private void CheckEntityType(LatticeRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (!ReferenceEquals(record.EntityType, EntityType))
        {
            throw new ArgumentException($"The record is a '{record.EntityType.Name}' of another schema or entity type, not a '{EntityType.Name}' of this database.", nameof(record));
        }
    }
}
