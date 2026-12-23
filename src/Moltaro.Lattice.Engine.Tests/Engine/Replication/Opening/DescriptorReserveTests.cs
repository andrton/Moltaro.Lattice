using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// Connections that say nothing leave the last quarter of the descriptors of the process free
// (docs/design/milestone-1-engine-contract.md, "The listener of a master"): while the last one accepted at an address has
// its number in that quarter and has not said its Hello, the master accepts no other there. The master listens at two
// addresses, and the test gives the limit, 1,024, and the numbers of the sockets accepted at the first
// (DescriptorNumbers). A child that opened at the second address shows that the master went on accepting meanwhile.
public sealed class DescriptorReserveTests
{
    private const int Limit = 1024;

    private const int LastBefore = 767;

    private const int FirstOfReserve = 768;

    // A third of the default SlowPeerTimeout.
    private static readonly TimeSpan HelloDeadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(Limit, LastBefore)]
    [InlineData(null, int.MaxValue)]
    public async Task A_silent_connection_below_the_reserve_or_without_a_limit_holds_nothing_up(int? limit, int number)
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(number);
        await using var master = await OpenAsync(waits, numbers, limit);
        using var silent = await numbers.ConnectSilentAsync(waits, master);

        await using var child = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master));

        Assert.Equal(2, numbers.Accepted);
        Assert.Equal(1, waits.Time.TimersDueIn(HelloDeadline));
    }

    // Another silent connection, accepted before the reserve was reached, leaves first: that makes no room for the child,
    // because the master waits for the very connection whose number lies in the reserve.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_behind_a_silent_connection_in_the_reserve_opens_once_that_connection_has_ended(bool atItsDeadline)
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(100, FirstOfReserve);
        await using var master = await OpenAsync(waits, numbers, Limit);
        using var before = await numbers.ConnectSilentAsync(waits, master);
        using var silent = await numbers.ConnectSilentAsync(waits, master);
        await using var child = EngineDatabase.Create(
            ReplicationNodes.ChildOptions(numbers.AtFirst(master), ReplicationNodes.BeyondTheBound), new EngineTestInputs());
        var opening = child.OpenAsync().AsTask();

        before.Dispose();
        await Eventually.HoldsAsync(() => waits.Time.TimersDueIn(HelloDeadline) == 1, "The master did not end the connection its peer left.");
        await using var elsewhere = await ReplicationNodes.OpenChildAsync(numbers.AtSecond(master));
        Assert.Equal(2, numbers.Accepted);
        Assert.False(opening.IsCompleted, "The child behind the silent connection opened before that one ended.");

        if (atItsDeadline)
        {
            waits.Time.Advance(HelloDeadline);
            Assert.Empty(await waits.EndAsync(silent));
        }
        else
        {
            silent.Dispose();
        }

        await opening.WaitAsync(Bound);
        Assert.Equal(3, numbers.Accepted);
        Assert.Equal(LatticeConnectionStateEnum.Connected, elsewhere.GetLocalStatus().Connection);
    }

    [Fact]
    public async Task Children_whose_numbers_lie_in_the_reserve_open_one_after_another_and_stay()
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(FirstOfReserve, Limit - 1);
        await using var master = await OpenAsync(waits, numbers, Limit);

        await using var first = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master));
        await using var second = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master));

        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, name: 8)).AsTask().WaitAsync(Bound);
        await first.WaitForPositionAsync(written.Position).AsTask().WaitAsync(Bound);
        await second.WaitForPositionAsync(written.Position).AsTask().WaitAsync(Bound);
        Assert.Equal(2, numbers.Accepted);
    }

    // The second silent connection waits in the queue of the system when the master closes.
    [Fact]
    public async Task A_close_while_the_master_accepts_nothing_ends_at_once_and_leaves_nothing_bound_or_held()
    {
        var allocator = new CountingNativeAllocator();
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(FirstOfReserve);
        await using var master = await OpenAsync(waits, numbers, Limit, allocator);
        var address = numbers.AtFirst(master);
        using var silent = await numbers.ConnectSilentAsync(waits, master);
        using var queued = await Peer.ConnectAsync(address);

        await master.CloseAsync().AsTask().WaitAsync(Bound);

        Assert.Empty(await silent.ReceiveUntilTheEndAsync());
        Assert.Empty(await queued.ReceiveUntilTheEndAsync());
        Assert.Equal(0, waits.Time.LiveTimers);
        allocator.ExpectEverythingReturned();
        using var listener = new TcpListener(IPAddress.Parse(address.Host), address.Port);
        listener.Start();
    }

    private static Task<EngineDatabase> OpenAsync(HelloWaits waits, DescriptorNumbers numbers, int? limit, CountingNativeAllocator? allocator = null) =>
        ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = new Uri("lattice://localhost:0"),
            OpenTimeout = ReplicationNodes.BeyondTheBound,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DeliveryTime = waits.Time,
            BeforeHelloRead = waits.ObserveRead,
            ResolveListenHostAsync = (_, _) => Task.FromResult(numbers.Addresses),
            DescriptorLimit = () => limit,
            DescriptorNumber = numbers.Of,
        });
}
