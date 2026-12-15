using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A request a child forwards reserves its estimate on the master when the coordinator first tries it, as a
// write submitted on the master does, and the check of its roots takes no memory after the turn of the
// connection (Memory.RootCheckTests). A request the master cannot hold beside what it stores is refused
// with WriteRejected and Memory, the child keeps its master, and the same write is accepted once memory is
// freed. The test holds the memory of the master once the request has arrived whole, before its handling
// starts, leaving the room given.
public sealed class ForwardedRequestRefusalTests
{
    private const long Limit = 16L * Segment;

    public static IEnumerable<TheoryDataRow<string, bool>> Rooms =>
    [
        new("nothing", false),
        new("less than the estimate", false),
        new("nothing", true),
        new("less than the estimate", true),
    ];

    [Theory]
    [MemberData(nameof(Rooms))]
    public async Task A_forwarded_write_the_master_cannot_hold_is_refused_with_Memory_and_the_child_keeps_its_master(string room, bool batch)
    {
        // A held array leaves between the room and 7 bytes more (LeaveAbout).
        var left = room switch
        {
            "nothing" => 0,
            _ => UnitEstimate(1) - 8,
        };
        var allocator = new CountingNativeAllocator();
        IDisposable? held = null;
        EngineDatabase? accepting = null;
        await using var master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = MasterAndChild.Loopback,
            MemoryLimit = Limit,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            ObserveMasterRequestFrame = receiver => held ??= LeaveAbout(accepting!, left, out _),
        });
        accepting = master;
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        var ready = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, Limit),
            new EngineTestInputs { DisableBackgroundMaintenance = true });
        await child.WaitForPositionAsync(ready.Position, Bound);

        try
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => WriteAsync(child, batch).WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.WriteRejected, refused.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
            Assert.Null(refused.OperationIndex);
        }
        finally
        {
            held?.Dispose();
        }

        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        ExpectAtRest(master, allocator);

        var written = await WriteAsync(child, batch).WaitAsync(Bound);
        await child.WaitForPositionAsync(written.Position, Bound);
        Assert.Equal(10, child.Set<PieceSchema.Piece>().Get(2L)?.Note?.Length);
        Assert.Contains(master.InspectHeld().Arrays, StartsOfTheImport);
    }

    // The starts of the descriptors that the import of the connection uses when it checks a root.
    private static bool StartsOfTheImport(HeldArray array) => array.Owner == "BlockImport" && array.ElementType == typeof(long);

    private static async Task<LatticeWriteResult> WriteAsync(EngineDatabase child, bool batch)
    {
        var piece = PieceSchema.Of(2, 8, note: 10);
        if (!batch)
        {
            return await child.Set<PieceSchema.Piece>().InsertAsync(piece);
        }

        var writes = child.CreateWriteBatch();
        writes.Insert(piece);
        return await writes.CommitAsync();
    }
}
