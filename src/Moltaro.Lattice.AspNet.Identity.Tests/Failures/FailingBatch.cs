using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Failures;

// A batch of FailingDatabase: the batch of the database, except that its commit may fail.
internal sealed class FailingBatch(FailingDatabase database, ILatticeWriteBatch batch) : ILatticeWriteBatch
{
    public int Count => batch.Count;

    public ValueTask<LatticeWriteResult> CommitAsync(CancellationToken cancellationToken = default) =>
        database.TakeFailure() is { } failure
            ? ValueTask.FromException<LatticeWriteResult>(failure)
            : batch.CommitAsync(cancellationToken);

    public ValueTask<LatticeWriteResult> CommitAsync(LatticeOperationId repeatOf, CancellationToken cancellationToken = default) =>
        batch.CommitAsync(repeatOf, cancellationToken);

    public void Insert<TEntity>(TEntity entity)
        where TEntity : class => batch.Insert(entity);

    public void Insert(LatticeRecord record) => batch.Insert(record);

    public void Replace<TEntity>(TEntity entity)
        where TEntity : class => batch.Replace(entity);

    public void Replace(LatticeRecord record) => batch.Replace(record);

    public void Upsert<TEntity>(TEntity entity)
        where TEntity : class => batch.Upsert(entity);

    public void Upsert(LatticeRecord record) => batch.Upsert(record);

    public void Delete<TEntity>(TEntity entity)
        where TEntity : class => batch.Delete(entity);

    public void Delete(LatticeRecord record) => batch.Delete(record);

    public void Delete<TEntity, TKey>(TKey key)
        where TEntity : class => batch.Delete<TEntity, TKey>(key);

    public void Delete<TKey>(string entityName, TKey key)
        where TKey : notnull => batch.Delete(entityName, key);

    public void Update(LatticeUpdate update) => batch.Update(update);

    public void Update(LatticeUpdate update, LatticeRevision expectedRevision) => batch.Update(update, expectedRevision);

    public void Dispose() => batch.Dispose();
}
