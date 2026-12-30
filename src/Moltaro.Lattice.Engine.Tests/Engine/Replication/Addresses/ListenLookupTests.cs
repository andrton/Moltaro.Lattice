using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Addresses;

// How a MemoryOnly master looks up the host of its ListenUri (the documentation of LatticeDatabaseOptions.ListenUri and
// OpenTimeout). The lookup is one that ends only when the test says so and ignores its token. A Durable master does the
// same with its store in hand (Persistence.Opening.DurableListenerTests).
public sealed class ListenLookupTests
{
    private static readonly Uri Named = new("lattice://localhost:0");

    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task The_open_returns_while_the_host_is_looked_up_and_fails_with_Unavailable_at_the_OpenTimeout_and_not_a_tick_before()
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        using var lookup = new HeldEngineCallback();
        await using var master = Create(Named, time, allocator, (_, _) => HoldAsync(lookup));

        var opening = master.OpenAsync().AsTask();
        Assert.False(opening.IsCompleted, "The open did not wait for the lookup it was given.");
        await lookup.ReachedAsync(opening);

        time.Advance(OpenTimeout - Tick);
        Assert.Equal(0, time.DeliverDueTimers());
        Assert.False(opening.IsCompleted, "The open ended a tick before its OpenTimeout.");

        time.Advance(Tick);
        time.DeliverDueTimers();
        var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.Contains(Named.Host, failure.Message, StringComparison.Ordinal);
        Assert.Contains(OpenTimeout.ToString(), failure.Message, StringComparison.Ordinal);
        ExpectNothingHeld(master, time, allocator);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("close")]
    public async Task The_token_of_the_open_and_a_close_end_the_lookup_with_OperationCanceledException(string end)
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        using var caller = new CancellationTokenSource();
        using var lookup = new HeldEngineCallback();
        await using var master = Create(Named, time, allocator, (_, _) => HoldAsync(lookup));

        var opening = master.OpenAsync(caller.Token).AsTask();
        Assert.False(opening.IsCompleted, "The open did not wait for the lookup it was given.");
        await lookup.ReachedAsync(opening);

        var closing = Task.CompletedTask;
        if (end == "token")
        {
            await caller.CancelAsync();
        }
        else
        {
            closing = master.CloseAsync().AsTask();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(Bound));
        await closing.WaitAsync(Bound);
        ExpectNothingHeld(master, time, allocator);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_name_with_no_address_fails_the_open_with_InvalidConfiguration_that_gives_the_reason_of_the_system(bool throws)
    {
        var time = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        var reason = new SocketException((int)SocketError.HostNotFound);
        await using var master = Create(Named, time, allocator,
            (_, _) => throws ? Task.FromException<IPAddress[]>(reason) : Task.FromResult<IPAddress[]>([]));

        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));

        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains(reason.Message, failure.Message, StringComparison.Ordinal);
        ExpectNothingHeld(master, time, allocator);
    }

    [Fact]
    public async Task A_master_given_an_address_looks_nothing_up_and_is_open_when_the_call_returns()
    {
        var lookups = 0;
        await using var master = Create(LoopbackAddresses.NextListenUri(), new ControlledTime(), new CountingNativeAllocator(), (_, _) =>
        {
            lookups++;
            return Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        });

        var opening = master.OpenAsync();

        Assert.True(opening.IsCompletedSuccessfully, "The open had not completed when its call returned.");
        await opening;
        Assert.Equal(0, lookups);
    }

    private static EngineDatabase Create(Uri listenUri, ControlledTime time, CountingNativeAllocator allocator,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve) =>
        EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = PieceSchema.Schema,
            ListenUri = listenUri,
            OpenTimeout = OpenTimeout,
        }, new EngineTestInputs { Allocator = allocator, DeliveryTime = time, ResolveListenHostAsync = resolve });

    private static async Task<IPAddress[]> HoldAsync(HeldEngineCallback lookup)
    {
        await lookup.HoldAsync();
        return [IPAddress.Loopback];
    }

    private static void ExpectNothingHeld(EngineDatabase master, ControlledTime time, CountingNativeAllocator allocator)
    {
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        Assert.Equal(0, master.Budget.Charged);
        Assert.Equal(0, time.LiveTimers);
        allocator.ExpectEverythingReturned();
    }
}
