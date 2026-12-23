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
        Assert.SkipUnless(!bothFamilies || Socket.OSSupportsIPv6, "The system has no IPv6.");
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
        using var again = new TcpListener(bound, port);
        again.Start();
    }

    // Each time the master has bound the port the system chose at the first address, the test takes it at the second,
    // the given number of times. A port the system chooses again after the last of them is given back.
    [Theory]
    [InlineData(Choices - 1)]
    [InlineData(Choices)]
    public async Task With_port_0_a_port_taken_at_another_address_is_chosen_again_and_the_tenth_choice_is_the_last(int taken)
    {
        var first = SeparateAddress();
        var second = SeparateAddress();
        var choices = 0;
        var holders = new Dictionary<int, TcpListener>();
        await using var master = EngineDatabase.Create(Options(port: 0), Resolving([first, second], afterFirst: port =>
        {
            if (++choices > taken)
            {
                if (holders.Remove(port, out var held))
                {
                    held.Dispose();
                }
            }
            else if (!holders.ContainsKey(port))
            {
                var holder = new TcpListener(second, port);
                holder.Start();
                holders.Add(port, holder);
            }
        }));

        try
        {
            if (taken == Choices)
            {
                await ExpectInUseAsync(master, second);
            }
            else
            {
                await master.OpenAsync().AsTask().WaitAsync(Bound);
                await ExpectLoadsAsync(master, first);
                await ExpectLoadsAsync(master, second);
            }

            Assert.Equal(Choices, choices);
        }
        finally
        {
            foreach (var holder in holders.Values)
            {
                holder.Dispose();
            }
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
