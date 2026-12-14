using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence;

public sealed class DurableListenerTests
{
    [Fact(Skip = "A resolver that ignores cancellation can hold leadership past the open deadline.")]
    public async Task An_uncancellable_lookup_cannot_keep_leadership_past_the_open_deadline()
    {
        var time = new ControlledTime();
        var resolving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var addresses = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider();
        await using var master = EngineDatabase.Create(Options(provider), new EngineTestInputs
        {
            DeliveryTime = time,
            ResolveListenHostAsync = (_, _) =>
            {
                resolving.SetResult();
                return addresses.Task;
            },
        });
        var opening = master.OpenAsync().AsTask();
        try
        {
            await resolving.Task.WaitAsync(Bound);
            time.Advance(TimeSpan.FromSeconds(10));
            time.DeliverDueTimers();
            var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
            Assert.True(provider.CancelledAtClose);
            Assert.True(provider.Released);
            Assert.Equal(1, provider.CloseCalls);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        }
        finally
        {
            addresses.SetResult([IPAddress.Loopback]);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stalled_lookup_obeys_the_original_open_deadline_and_caller_cancellation(bool cancel)
    {
        var time = new ControlledTime();
        using var caller = new CancellationTokenSource();
        var resolving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ControlledProvider
        {
            Acquiring = _ =>
            {
                time.Advance(TimeSpan.FromSeconds(7));
                return Task.CompletedTask;
            },
        };
        await using var master = EngineDatabase.Create(Options(provider), new EngineTestInputs
        {
            DeliveryTime = time,
            ResolveListenHostAsync = async (_, token) =>
            {
                resolving.SetResult();
                await Task.Delay(Bound, token);
                return [IPAddress.Loopback];
            },
        });
        var opening = master.OpenAsync(caller.Token).AsTask();
        await resolving.Task.WaitAsync(Bound);
        Assert.False(opening.IsCompleted);
        if (cancel)
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(Bound));
        }
        else
        {
            time.Advance(TimeSpan.FromSeconds(3));
            time.DeliverDueTimers();
            var failure = await Assert.ThrowsAsync<LatticeException>(() => opening.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }

        Assert.True(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_name_with_no_address_reports_configuration_failure_and_releases_leadership(bool throws)
    {
        var provider = new ControlledProvider { Releasing = _ => Task.FromException(new IOException()) };
        var reason = new SocketException((int)SocketError.HostNotFound);
        await using var master = EngineDatabase.Create(Options(provider), new EngineTestInputs
        {
            ResolveListenHostAsync = (_, _) => throws ? Task.FromException<IPAddress[]>(reason) : Task.FromResult<IPAddress[]>([]),
        });
        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync().AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        Assert.Contains(reason.Message, failure.Message);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    [Fact]
    public async Task A_resolved_listener_announces_the_configured_host_and_accepts_a_child()
    {
        await using var master = await LatticeDatabase.OpenAsync(Options(new ControlledProvider()));
        Assert.Equal("localhost", master.ListenUri!.Host);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri);
        Assert.Equal(master.Position, child.Position);
    }

    [Fact]
    public async Task Expiry_before_ready_still_wins_when_the_caller_cancels_during_listener_cleanup()
    {
        using var caller = new CancellationTokenSource();
        var time = new ControlledTime();
        var provider = new ControlledProvider
        {
            Releasing = _ =>
            {
                caller.Cancel();
                return Task.FromException(new IOException());
            },
        };
        await using var master = EngineDatabase.Create(Options(provider), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeMasterReady = () => time.Advance(TimeSpan.FromSeconds(10)),
        });
        var failure = await Assert.ThrowsAsync<LatticeException>(() => master.OpenAsync(caller.Token).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        Assert.True(provider.CancelledAtClose);
        Assert.True(provider.Released);
        Assert.Equal(1, provider.CloseCalls);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
    }

    private static LatticeDatabaseOptions Options(ControlledProvider provider) => new()
    {
        Schema = PieceSchema.Schema,
        PersistenceProvider = provider,
        ListenUri = new Uri("lattice://localhost:0"),
        OpenTimeout = TimeSpan.FromSeconds(10),
    };
}
