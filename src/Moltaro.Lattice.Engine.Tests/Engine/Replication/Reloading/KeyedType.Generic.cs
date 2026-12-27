using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

internal sealed class KeyedType<TEntity, TView, TKey>(Func<int, TEntity> entityOf, Func<int, TKey> keyOf, LatticeViewFunc<TView, long> valueOf) : KeyedType
    where TEntity : KeyedSchema.Keyed
    where TView : ILatticeEntityView<TView, TEntity>, allows ref struct
    where TKey : notnull
{
    public override IEnumerable<(string Form, Func<long?> Read)> Reads(EngineDatabase node, int number)
    {
        var (entities, records, key) = (node.Set<TEntity>(), RecordsOf(node), keyOf(number));

        return
        [
            ("get by class", () => entities.Get(key)?.Value),
            ("get by name", () => records.Get(key)?.Get<long>("Value")),
            ("get with its revision by class", () => entities.TryGet(key, out var found, out _) ? found.Value : null),
            ("get with its revision by name", () => records.TryGet(key, out var found, out _) ? found.Get<long>("Value") : null),
            ("view by class", () => entities.TryView(key, valueOf, out var value) ? value : null),
            ("view by name", () => records.TryView(key, static view => view["Value"].Get<long>(), out var value) ? value : null),
        ];
    }

    public override Task PutAsync(EngineDatabase node, int number, long value) =>
        node.Set<TEntity>().UpsertAsync(EntityOf(number, value)).AsTask().WaitAsync(TestWait.Bound);

    public override Task<LatticeWriteResult> DeleteAsync(EngineDatabase node, int number, LatticeOperationId? repeatOf = null)
    {
        var (entities, key) = (node.Set<TEntity>(), keyOf(number));
        var deleting = repeatOf is { } id ? entities.DeleteAsync(key, id) : entities.DeleteAsync(key);
        return deleting.AsTask().WaitAsync(TestWait.Bound);
    }

    public override ILatticeWriteBatch Prepare(EngineDatabase node, int inserted, int upserted, int deleted, long value)
    {
        var batch = node.CreateWriteBatch();
        batch.Insert(EntityOf(inserted, value));
        batch.Upsert(RecordOf(node, upserted, value));
        batch.Delete<TEntity, TKey>(keyOf(deleted));
        return batch;
    }

    public override LatticeUpdate PrepareUpdate(EngineDatabase node, int number, bool byName, long value)
    {
        var update = byName ? RecordsOf(node).CreateUpdate(keyOf(number)) : node.Set<TEntity>().CreateUpdate(keyOf(number));
        update.Assign("Value", value);
        return update;
    }

    private static ILatticeSet RecordsOf(EngineDatabase node) => node.Set(typeof(TEntity).Name);

    private TEntity EntityOf(int number, long value)
    {
        var entity = entityOf(number);
        entity.Value = value;
        return entity;
    }

    private LatticeRecord RecordOf(EngineDatabase node, int number, long value)
    {
        var record = new LatticeRecord(RecordsOf(node).EntityType) { ["Value"] = value };
        if (keyOf(number) is PrimaryKey composite)
        {
            (record["Part"], record["Key"]) = (composite.Get<long>(0), composite.Get<string>(1));
        }
        else
        {
            record["Key"] = keyOf(number);
        }

        return record;
    }
}
