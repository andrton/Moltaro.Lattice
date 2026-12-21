using Moltaro.Lattice.Access;

namespace Moltaro.Lattice.AspNet.Identity.Tests.Failures;

// A database that ends a commit of a batch with the failure a test asks for. A master of the tests
// never reports a lost answer or a child that lags, so the test puts this one between it and the stores.
internal sealed class FailingDatabase(ILatticeDatabase database) : ILatticeDatabase
{
    private LatticeException? _nextFailure;

    // The next batch that is committed is not executed and ends so. The ones after it commit as usual.
    public void FailNextCommit(LatticeException failure) => _nextFailure = failure;

    internal LatticeException? TakeFailure() => Interlocked.Exchange(ref _nextFailure, null);

    public ILatticeWriteBatch CreateWriteBatch() => new FailingBatch(this, database.CreateWriteBatch());

    public LatticeDatabaseStateEnum State => database.State;

    public LatticeSchema Schema => database.Schema;

    public LatticePosition Position => database.Position;

    public ILatticeLocks Locks => database.Locks;

    public Uri? ListenUri => database.ListenUri;

    public ILatticeSet<TEntity> Set<TEntity>()
        where TEntity : class => database.Set<TEntity>();

    public ILatticeSet Set(string entityName) => database.Set(entityName);

    public LatticeDatabaseStatus GetLocalStatus() => database.GetLocalStatus();

    public ValueTask<LatticeOperationStatus> GetOperationStatusAsync(LatticeOperationId id, CancellationToken cancellationToken = default) =>
        database.GetOperationStatusAsync(id, cancellationToken);

    public ValueTask WaitForPositionAsync(LatticePosition position, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        database.WaitForPositionAsync(position, timeout, cancellationToken);

    public ValueTask OpenAsync(CancellationToken cancellationToken = default) => database.OpenAsync(cancellationToken);

    public ValueTask CloseAsync(CancellationToken cancellationToken = default) => database.CloseAsync(cancellationToken);

    public ValueTask DisposeAsync() => database.DisposeAsync();

    public void Dispose() => database.Dispose();
}
