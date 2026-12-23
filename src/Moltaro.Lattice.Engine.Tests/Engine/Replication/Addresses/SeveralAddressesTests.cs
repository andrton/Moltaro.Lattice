using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Addresses;

// A master whose ListenUri has a name of several addresses listens at every one of them that its machine has, all at one
// port, or its open fails and it listens at none (the remarks of LatticeDatabaseOptions.ListenUri). The test decides what
// the name resolves to; its addresses are apart from 127.0.0.1 (ReplicationNodes.SeparateLoopback), so that no other test
// has their ports.
public sealed class SeveralAddressesTests
{
    // How often a master lets the system choose the port in all.
    private const int Choices = 10;

    // An address reserved for documentation: no machine has it, and a system refuses to bind it with AddressNotAvailable.
    private static readonly IPAddress Absent = IPAddress.Parse("203.0.113.7");

    private static readonly string InUse = new SocketException((int)SocketError.AddressAlreadyInUse).Message;

    // The name resolves to the first address twice, which is listened at once.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_master_listens_at_every_address_of_its_name_at_one_port_and_a_child_loads_through_each(bool durable, bool bothFamilies)
    {
        Assert.SkipUnless(!bothFamilies || IPv6Loopback.Exists, IPv6Loopback.Missing);
        var first = bothFamilies ? IPAddress.IPv6Loopback : SeparateAddress();
        var second = bothFamilies ? IPAddress.Loopback : SeparateAddress();
        await using var master = await ReplicationNodes.OpenMasterAsync(Options(port: 0, durable), Resolving([first, second, first]));
        var address = master.ListenUri!;
        Assert.Equal("localhost", address.Host);
        Assert.NotEqual(0, address.Port);

        await ExpectLoadsAsync(master, first);
        await ExpectLoadsAsync(master, second);
    }

    [Fact]
    public async Task An_address_the_machine_does_not_have_is_left_out_and_the_port_is_chosen_at_the_next()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(Options(port: 0), Resolving([Absent, IPAddress.Loopback]));
        Assert.Equal("localhost", master.ListenUri!.Host);
        Assert.NotEqual(0, master.ListenUri.Port);

        await ExpectLoadsAsync(master, IPAddress.Loopback);
    }

    [Fact]
    public async Task A_name_with_no_address_of_the_machine_fails_the_open_with_the_host_and_the_address_tried()
    {
        var allocator = new CountingNativeAllocator();
        await using var master = EngineDatabase.Create(Options(port: 0), Resolving([Absent], allocator));

        var failure = await ExpectRefusedAsync(master, Absent);

        Assert.Contains("localhost", failure.Message, StringComparison.Ordinal);
        allocator.ExpectEverythingReturned();
    }

    // Before the address in use the name has one the master can bind, or one its machine does not have: leaving that one out
    // does not hide why the other failed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_port_in_use_at_one_address_of_the_name_fails_the_open_with_that_address_and_leaves_nothing_bound(bool absent)
    {
        var bound = SeparateAddress();
        var second = SeparateAddress();
        using var other = new TcpListener(second, 0);
        other.Start();
        var port = ((IPEndPoint)other.LocalEndpoint).Port;
        var allocator = new CountingNativeAllocator();
        await using var master = EngineDatabase.Create(Options(port), Resolving([absent ? Absent : bound, second], allocator));

        await ExpectInUseAsync(master, second);
        allocator.ExpectEverythingReturned();
        if (!absent)
        {
            ExpectFree(bound, [port]);
        }
    }

    // Each of the first choices of the system, the given number of them, is taken at the second address once the master has
    // bound it at the first (TakenPorts). A choice the master gave up is free at the first address again: Windows is the
    // guard of that, since Linux lets the test listen beside a socket that is bound and does not listen.
    [Theory]
    [InlineData(Choices - 1)]
    [InlineData(Choices)]
    public async Task With_port_0_a_port_taken_at_another_address_is_chosen_again_and_the_tenth_choice_is_the_last(int taken)
    {
        var first = SeparateAddress();
        var second = SeparateAddress();
        using var ports = new TakenPorts(second, taken);
        await using var master = EngineDatabase.Create(Options(port: 0), Resolving([first, second], afterFirst: ports.OnChoice));

        if (taken == Choices)
        {
            await ExpectInUseAsync(master, second);
            Assert.Equal(Choices, ports.Choices.Count);
            ExpectFree(first, ports.Choices);
            return;
        }

        await master.OpenAsync().AsTask().WaitAsync(Bound);
        await ExpectLoadsAsync(master, first);
        await ExpectLoadsAsync(master, second);
        Assert.Equal(Choices, ports.Choices.Count);
        var port = master.ListenUri!.Port;
        ExpectFree(first, ports.Choices.Where(choice => choice != port));

        await master.CloseAsync().AsTask().WaitAsync(Bound);
        ExpectFree(first, [port]);
        ExpectFree(second, [port]);
    }

    // Windows refuses ::1 with AccessDenied, not with AddressAlreadyInUse, where another program has the port exclusively at
    // every IPv6 address.
    [Fact]
    public async Task With_port_0_a_port_another_program_has_at_every_IPv6_address_is_chosen_again()
    {
        Assert.SkipUnless(IPv6Loopback.Exists, IPv6Loopback.Missing);
        var first = SeparateAddress();
        using var ports = new TakenPorts(IPAddress.IPv6Any, count: 1);
        await using var master = await ReplicationNodes.OpenMasterAsync(Options(port: 0),
            Resolving([first, IPAddress.IPv6Loopback], afterFirst: ports.OnChoice));

        Assert.Equal(2, ports.Choices.Count);
        await ExpectLoadsAsync(master, first);
        await ExpectLoadsAsync(master, IPAddress.IPv6Loopback);
    }

    // A socket that still listens there, and on Windows one that is only bound, makes this listen fail.
    private static void ExpectFree(IPAddress address, IEnumerable<int> ports)
    {
        foreach (var port in ports.Distinct())
        {
            using var listener = new TcpListener(address, port);
            listener.Start();
        }
    }

    private static async Task ExpectLoadsAsync(EngineDatabase master, IPAddress address)
    {
        await using var child = await ReplicationNodes.OpenChildAsync(new UriBuilder("lattice", address.ToString(), master.ListenUri!.Port).Uri);
        Assert.Equal(master.Position, child.Position);
    }

    private static async Task ExpectInUseAsync(EngineDatabase master, IPAddress address)
    {
        var failure = await ExpectRefusedAsync(master, address);
        Assert.Contains(InUse, failure.Message, StringComparison.Ordinal);
    }

    private static async Task<LatticeException> ExpectRefusedAsync(EngineDatabase master, IPAddress address)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains(address.ToString(), failure.Message, StringComparison.Ordinal);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        return failure;
    }

    private static IPAddress SeparateAddress() => IPAddress.Parse(ReplicationNodes.SeparateLoopback().Host);

    private static LatticeDatabaseOptions Options(int port, bool durable = false) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = durable ? LatticePersistenceModeEnum.Durable : LatticePersistenceModeEnum.MemoryOnly,
        PersistenceProvider = durable ? new ControlledProvider() : null,
        Schema = PieceSchema.Schema,
        ListenUri = new Uri($"lattice://localhost:{port}"),
    };

    private static EngineTestInputs Resolving(IPAddress[] addresses, CountingNativeAllocator? allocator = null, Action<int>? afterFirst = null) => new()
    {
        Allocator = allocator,
        ResolveListenHostAsync = (_, _) => Task.FromResult(addresses),
        AfterFirstListenAddress = afterFirst,
    };
}
