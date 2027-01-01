namespace Moltaro.Lattice.Engine.Writes.Calls;

// One query for the receipts of the operations.
internal sealed class LookupCall(ILatticePersistenceSession session, ReadOnlyMemory<LatticeOperationId> ids)
    : SessionCall<IReadOnlyList<LatticePersistenceReceipt?>>
{
    protected override ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> MakeAsync(CancellationToken cancellationToken) =>
        session.FindReceiptsAsync(ids, cancellationToken);
}
