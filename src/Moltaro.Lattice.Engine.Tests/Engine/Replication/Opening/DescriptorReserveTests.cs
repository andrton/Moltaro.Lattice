using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Opening;

// Connections that say nothing leave the last quarter of the descriptors of the process free
// (docs/design/milestone-1-engine-contract.md, "The listener of a master"): while the last one accepted at an address has
// its number in that quarter and has not said its Hello, the master accepts no other there. The master listens at two
// addresses, and most tests give the limit, 1,024, and the numbers of the sockets accepted at the first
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

        await using var child = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master), new EngineTestInputs { Time = new StillTime() });

        Assert.Equal(2, numbers.Accepted);
        Assert.Equal(1, waits.Time.TimersDueIn(HelloDeadline));
    }

    // Another silent connection, accepted before the reserve was reached, leaves first: that makes no room for the next
    // one, because the master waits for the very connection whose number lies in the reserve.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_next_connection_waits_until_the_silent_one_in_the_reserve_has_ended_also_when_that_one_sent_a_part_of_its_Hello(
        bool part, bool atItsDeadline)
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(100, FirstOfReserve);
        await using var master = await OpenAsync(waits, numbers, Limit);
        using var before = await numbers.ConnectSilentAsync(waits, master);
        using var silent = await numbers.ConnectSilentAsync(waits, master);
        if (part)
        {
            await waits.SendPartAsync(silent, "LATT"u8.ToArray());
        }

        using var next = await Peer.ConnectAsync(numbers.AtFirst(master));

        before.Dispose();
        await Eventually.HoldsAsync(() => waits.Time.TimersDueIn(HelloDeadline) == 1 || numbers.Accepted == 3,
            "The master did not end the connection its peer left.");
        await using var elsewhere = await ReplicationNodes.OpenChildAsync(numbers.AtSecond(master), new EngineTestInputs { Time = new StillTime() });
        Assert.Equal(2, numbers.Accepted);

        if (atItsDeadline)
        {
            waits.Time.Advance(HelloDeadline);
            Assert.Empty(await waits.EndAsync(silent));
        }
        else
        {
            silent.Dispose();
        }

        await numbers.AcceptedAsync(3);
        next.Dispose();
        await using var child = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master), new EngineTestInputs { Time = new StillTime() });
        Assert.Equal(LatticeConnectionStateEnum.Connected, elsewhere.GetLocalStatus().Connection);
    }

    // A connection takes the lock of the writes before it closes its socket. The test holds that lock while the master
    // accepts a connection at the other address, so that a wait which ended too early would show.
    [Fact]
    public async Task The_next_connection_is_accepted_only_once_the_socket_of_the_ended_one_is_closed()
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(FirstOfReserve);
        await using var master = await OpenAsync(waits, numbers, Limit);
        using var silent = await numbers.ConnectSilentAsync(waits, master);
        using var next = await Peer.ConnectAsync(numbers.AtFirst(master));

        using (HeldWrites.Start(master.Parts!.Delivery.Writes))
        {
            silent.Dispose();
            await Eventually.HoldsAsync(() => waits.Time.TimersDueIn(HelloDeadline) == 0 || numbers.Accepted == 2,
                "The master did not see that the peer left.");
            using var elsewhere = await waits.ConnectAsync(numbers.AtSecond(master));
        }

        await numbers.AcceptedAsync(2);
        Assert.True(numbers.PreviousWasClosed, "The next connection was accepted while the socket of the ended one was open.");
    }

    [Fact]
    public async Task A_silent_connection_in_the_reserve_holds_up_the_next_one_at_its_address_and_none_at_another()
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(FirstOfReserve);
        await using var master = await OpenAsync(waits, numbers, Limit);

        await ExpectOnlyTheNextAtItsAddressHeldUpAsync(waits, numbers, master);
    }

    // The reserve of a limit of 4 begins at 3, and every handle of a socket is at least that.
    [Fact]
    public async Task The_number_of_a_connection_is_the_handle_of_its_socket()
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers();
        await using var master = await OpenAsync(waits, numbers, () => 4, number: null);

        await ExpectOnlyTheNextAtItsAddressHeldUpAsync(waits, numbers, master);
    }

    // The number given lies in the reserve of any limit, and in none where the master found no limit.
    [Fact]
    public async Task On_Linux_the_limit_is_the_one_the_system_tells_of_the_process()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only Linux tells a process its limit in a file.");
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers();
        await using var master = await OpenAsync(waits, numbers, limit: null, _ => long.MaxValue - 1);

        await ExpectOnlyTheNextAtItsAddressHeldUpAsync(waits, numbers, master);
    }

    [Fact]
    public async Task A_child_in_the_reserve_that_said_its_Hello_and_waits_for_its_turn_to_load_holds_nothing_up()
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(FirstOfReserve);
        using var replies = new HeldReplies();
        await using var master = await OpenAsync(waits, numbers, Limit, replies: replies);
        var options = ReplicationNodes.ChildOptions(numbers.AtFirst(master), ReplicationNodes.BeyondTheBound);
        await using var loading = EngineDatabase.Create(options, new EngineTestInputs { Time = new StillTime() });
        await using var waiting = EngineDatabase.Create(options, new EngineTestInputs { Time = new StillTime() });
        replies.Hold();
        var first = loading.OpenAsync().AsTask();
        await replies.EnteredAsync(1);
        var second = waiting.OpenAsync().AsTask();
        await TurnMaster.WaitingAsync(master, 1);

        using var third = await numbers.ConnectSilentAsync(waits, master);

        Assert.Equal(3, numbers.Accepted);
        Assert.Equal(1, master.LoadTurns!.Waiting);
        replies.Dispose();
        await first.WaitAsync(Bound);
        await second.WaitAsync(Bound);
    }

    [Fact]
    public async Task Children_whose_numbers_lie_in_the_reserve_open_one_after_another_and_stay()
    {
        var waits = new HelloWaits();
        var numbers = new DescriptorNumbers(FirstOfReserve, Limit - 1);
        await using var master = await OpenAsync(waits, numbers, Limit);

        await using var first = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master), new EngineTestInputs { Time = new StillTime() });
        await using var second = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master), new EngineTestInputs { Time = new StillTime() });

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

    // The accept that is already pending at the second address lets one child in whatever the master waits for, so it is
    // the second child there that shows it. A timer runs for each connection that has not said its Hello.
    private static async Task ExpectOnlyTheNextAtItsAddressHeldUpAsync(HelloWaits waits, DescriptorNumbers numbers, EngineDatabase master)
    {
        using var silent = await numbers.ConnectSilentAsync(waits, master);
        using var next = await Peer.ConnectAsync(numbers.AtFirst(master));

        await using var first = await ReplicationNodes.OpenChildAsync(numbers.AtSecond(master), new EngineTestInputs { Time = new StillTime() });
        await using var second = await ReplicationNodes.OpenChildAsync(numbers.AtSecond(master), new EngineTestInputs { Time = new StillTime() });
        Assert.Equal(1, waits.Time.TimersDueIn(HelloDeadline));

        silent.Dispose();
        next.Dispose();
        await using var later = await ReplicationNodes.OpenChildAsync(numbers.AtFirst(master), new EngineTestInputs { Time = new StillTime() });
    }

    private static Task<EngineDatabase> OpenAsync(HelloWaits waits, DescriptorNumbers numbers, int? limit, CountingNativeAllocator? allocator = null,
        HeldReplies? replies = null) =>
        OpenAsync(waits, numbers, () => limit, numbers.Of, allocator, replies);

    // Without a limit or a number given the master takes its own. It loads one child at a time.
    private static Task<EngineDatabase> OpenAsync(HelloWaits waits, DescriptorNumbers numbers, Func<long?>? limit, Func<Socket, long>? number,
        CountingNativeAllocator? allocator = null, HeldReplies? replies = null) =>
        ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = new Uri("lattice://localhost:0"),
            OpenTimeout = ReplicationNodes.BeyondTheBound,
            ConcurrentChildLoadLimit = 1,
        }, new EngineTestInputs
        {
            Allocator = allocator,
            DeliveryTime = waits.Time,
            BeforeHelloRead = waits.ObserveRead,
            BeforeMasterSend = replies is null ? null : replies.WaitAsync,
            ResolveListenHostAsync = (_, _) => Task.FromResult(numbers.Addresses),
            DescriptorLimit = limit,
            DescriptorNumber = number,
        });
}
