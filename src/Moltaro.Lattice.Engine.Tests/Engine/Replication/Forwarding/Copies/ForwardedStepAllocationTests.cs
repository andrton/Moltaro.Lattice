using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Constants;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Copies;

// What the steps of a forwarded write allocate beside its data. At many callers the slowest writes are those that meet a
// garbage collection, so a hundred bytes more for each write show there.
[Collection<ManagedAllocationCollection>]
public sealed class ForwardedStepAllocationTests
{
    // 1,216 bytes on .NET 10. A copy of the reply kept over the wait for its application takes 176 more.
    private const long MostBytesOfCall = 1_280;

    private const int Writes = 1_001;

    [Fact(Skip = "The figures belong to the optimized build that ships; a Debug build allocates more on its asynchronous paths.",
        SkipType = typeof(WriteUnitBaseTests), SkipUnless = nameof(WriteUnitBaseTests.Optimized))]
    public async Task The_call_of_a_forwarded_write_allocates_at_most_1280_bytes()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var stored = master.Set("Piece");
        await stored.InsertAsync(PieceSchema.RecordOf(stored.EntityType, 1, 8, data: 0));

        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        await child.WaitForPositionAsync(master.Position, Bound);
        var pieces = child.Set("Piece");
        var versions = new[] { Version(pieces, count: 1), Version(pieces, count: 2) };

        // The call returns once the request is queued, with the state that waits for the reply.
        var figures = new long[Writes];
        for (var write = 0; write < Writes; write++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var written = pieces.ReplaceAsync(versions[write % 2]);
            figures[write] = GC.GetAllocatedBytesForCurrentThread() - before;
            await written;
        }

        var figure = figures.Order().ElementAt(Writes / 2);
        Assert.True(figure <= MostBytesOfCall, $"The call of a forwarded write allocated {figure} bytes.");
    }

    private static LatticeRecord Version(ILatticeSet set, int count)
    {
        var record = PieceSchema.RecordOf(set.EntityType, 1, 8, data: 0);
        record["Count"] = count;
        return record;
    }
}
