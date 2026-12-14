using Npgsql;

namespace Moltaro.Lattice.PostgreSql;

// One dedicated connection owns the store's advisory lock. The number binds the
// session to this acquisition (docs/design/operation-retry-protocol.md). The engine
// calls CloseAsync once, after it has finished with the catalog.
internal sealed class PostgreSqlSession(NpgsqlConnection connection, byte[] catalog, long leadershipNumber)
    : ILatticePersistenceSession
{
    public ReadOnlyMemory<byte> Catalog { get; } = catalog;
    internal long LeadershipNumber { get; } = leadershipNumber;

    public LatticePersistenceHead HeadAtOpen => throw new NotSupportedException();

    public ValueTask<bool> AdmitAsync(
        ReadOnlyMemory<byte> admissionState,
        ReadOnlyMemory<LatticePersistenceAdmission> admissions,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<ulong> CommitAsync(
        ulong expectedSequence, long lastRootId,
        ReadOnlyMemory<LatticePersistenceDecision> decisions,
        CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(
        LatticeOperationId operationId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<LatticeJournalEntry> ReadJournalAsync(
        ulong afterSequence, ulong throughSequence, CancellationToken cancellationToken) => throw new NotSupportedException();

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        try
        {
            // On a normal close confirm release before a replacement can try to open.
            cancellationToken.ThrowIfCancellationRequested();
            await using var release = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock_all()", connection);
            await release.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NpgsqlException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new LatticeException(LatticeErrorEnum.Unavailable, "Could not release PostgreSQL leadership.", error);
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
