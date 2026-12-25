using Xunit;

namespace Moltaro.Lattice.TestSupport.Persistence;

// The lookup of one operation, for the tests that ask for one at a time.
internal static class ReceiptLookup
{
    public static async ValueTask<LatticePersistenceReceipt?> FindReceiptAsync(this ILatticePersistenceSession session,
        LatticeOperationId operationId, CancellationToken cancellationToken) =>
        Assert.Single(await session.FindReceiptsAsync(new[] { operationId }, cancellationToken));
}
