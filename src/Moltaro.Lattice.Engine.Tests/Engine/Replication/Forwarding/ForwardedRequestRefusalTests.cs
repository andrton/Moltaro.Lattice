using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A forwarded request reserves its estimate on the master when the coordinator first tries it, and the check of
// its roots takes no memory after the turn (Memory.RootCheckTests): a refused request and a committed one leave
// the starts of its import as the turn took them. Refused with Memory when it does not fit beside what the master
// stores, nothing being retired; accepted when its estimate fits. The memory of the master is held once the
// request has arrived whole, before its handling starts, leaving the room given.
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
        await using var nodes = await HeldMaster.OpenAsync(left);
        var starts = Assert.Single(nodes.Master.InspectHeld().Arrays, StartsOfTheImport);

        try
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => WriteAsync(nodes.Child, batch).WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.WriteRejected, refused.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
            Assert.Null(refused.OperationIndex);
        }
        finally
        {
            nodes.Held?.Dispose();
        }

        Assert.Null(nodes.Master.Set<PieceSchema.Piece>().Get(2L));
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        ExpectAtRest(nodes.Master, nodes.Allocator);

        var written = await WriteAsync(nodes.Child, batch).WaitAsync(Bound);
        await nodes.Child.WaitForPositionAsync(written.Position, Bound);
        Assert.Equal(10, nodes.Child.Set<PieceSchema.Piece>().Get(2L)?.Note?.Length);
        Assert.Equal(starts, Assert.Single(nodes.Master.InspectHeld().Arrays, StartsOfTheImport));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forwarded_write_whose_estimate_fits_the_room_left_commits(bool batch)
    {
        await using var nodes = await HeldMaster.OpenAsync(UnitEstimate(1));
        LatticeWriteResult written;

        try
        {
            written = await WriteAsync(nodes.Child, batch).WaitAsync(Bound);
        }
        finally
        {
            nodes.Held?.Dispose();
        }

        Assert.True(written.Changed);
        await nodes.Child.WaitForPositionAsync(written.Position, Bound);
        Assert.Equal(10, nodes.Master.Set<PieceSchema.Piece>().Get(2L)?.Note?.Length);
        await Settled.WaitAsync(nodes.Master, nodes.Child);
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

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

    // A master that holds piece 1 and nothing retired, and its child. The master holds its memory at the first
    // forwarded frame it accepts, leaving the room given (Held), until the test lets it go.
    private sealed class HeldMaster : IAsyncDisposable
    {
        private EngineDatabase? _master;

        private EngineDatabase? _child;

        public EngineDatabase Master => _master!;

        public EngineDatabase Child => _child!;

        public CountingNativeAllocator Allocator { get; } = new();

        public IDisposable? Held { get; private set; }

        public static async Task<HeldMaster> OpenAsync(long left)
        {
            var nodes = new HeldMaster();
            try
            {
                nodes._master = EngineDatabase.Create(new LatticeDatabaseOptions
                {
                    DatabaseName = TestOptions.DatabaseName,
                    Schema = PieceSchema.Schema,
                    PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                    ListenUri = LoopbackAddresses.NextListenUri(),
                    MemoryLimit = Limit,
                }, new EngineTestInputs
                {
                    Allocator = nodes.Allocator,
                    DisableBackgroundMaintenance = true,
                    ObserveMasterRequestFrame = receiver => nodes.Held ??= LeaveAbout(nodes.Master, left, out _),
                });
                await nodes.Master.OpenAsync().AsTask().WaitAsync(Bound);
                var ready = await nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
                nodes._child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(nodes.Master.ListenUri!, ReplicationNodes.BeyondTheBound, Limit),
                    new EngineTestInputs { DisableBackgroundMaintenance = true });
                await nodes.Child.WaitForPositionAsync(ready.Position, Bound);

                // The premise: nothing is retired that a resolution could free.
                Assert.Equal(0, nodes.Master.DrainedCounters().RetiredIndexBytes);
                Assert.Equal(0, nodes.Master.Counters.Arena.RetiredBytes);
                return nodes;
            }
            catch
            {
                await nodes.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_child is not null)
            {
                await _child.DisposeAsync();
            }

            if (_master is not null)
            {
                await _master.DisposeAsync();
            }
        }
    }
}
