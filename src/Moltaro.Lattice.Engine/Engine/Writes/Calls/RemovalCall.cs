namespace Moltaro.Lattice.Engine.Writes.Calls;

// One removal of receipts of the retired generations.
internal sealed class RemovalCall(ILatticePersistenceSession session, long throughGeneration, int limit) : SessionCall<int>
{
    protected override bool ChangesStore => true;

    protected override ValueTask<int> MakeAsync(CancellationToken cancellationToken) =>
        session.RemoveReceiptsAsync(throughGeneration, limit, cancellationToken);
}
