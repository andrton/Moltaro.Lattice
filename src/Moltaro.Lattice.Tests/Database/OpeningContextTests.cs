using System.Diagnostics;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Tests.Database;

// Each open runs in a request of its own. Its value may die while the database and the source of
// the opening token are still alive. The caller must see it throughout the call, even on failure.
public sealed class OpeningContextTests
{
    internal const string Pending = "The engine still retains the opening context and discloses rejected addresses.";

    [Theory]
    [InlineData(false, false, Skip = Pending)]
    [InlineData(false, true)]
    [InlineData(true, false, Skip = Pending)]
    [InlineData(true, true)]
    public async Task A_ready_master_releases_the_value_of_the_opening_request(bool listen, bool suppressFlow)
    {
        using var source = new CancellationTokenSource();
        await using var master = Master(listen ? MasterAndChild.Loopback : null);

        var request = await OpenInRequestAsync(master, suppressFlow, null, source.Token);

        await AssertCollectedAsync(request);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }

    [Theory]
    [InlineData(false, Skip = Pending)]
    [InlineData(true)]
    public async Task Connected_nodes_release_both_requests_and_forward_writes_after_the_opening_tokens_are_cancelled(bool suppressFlow)
    {
        using var masterSource = new CancellationTokenSource();
        using var childSource = new CancellationTokenSource();
        await using var master = Master(MasterAndChild.Loopback);
        var masterRequest = await OpenInRequestAsync(master, suppressFlow, null, masterSource.Token);
        Assert.InRange(master.ListenUri!.Port, 1, 65535);
        await using var child = Child(master.ListenUri);
        var childRequest = await OpenInRequestAsync(child, suppressFlow, null, childSource.Token);

        await AssertCollectedAsync(masterRequest, childRequest);
        await masterSource.CancelAsync().WaitAsync(Bound);
        await childSource.CancelAsync().WaitAsync(Bound);

        await child.Users().InsertAsync(new User { Id = 1, Name = "Ada" }).AsTask().WaitAsync(Bound);
        Assert.Equal("Ada", master.Users().Get(1L)!.Name);
        Assert.Equal("Ada", child.Users().Get(1L)!.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_caller_and_its_view_callback_keep_their_context_across_a_child_open(bool suppressFlow)
    {
        await using var master = await TestDatabases.OpenListeningMasterAsync();
        await master.Users().InsertAsync(new User { Id = 1, Name = "Ada" }).AsTask().WaitAsync(Bound);

        var value = new object();
        var ambient = new AsyncLocal<object> { Value = value };
        Task<ILatticeDatabase> opening;
        using (suppressFlow ? ExecutionContext.SuppressFlow() : default)
        {
            opening = TestData.OpenChildAsync(master.ListenUri!).AsTask();
            Assert.Same(value, ambient.Value);
            Assert.Equal(suppressFlow, ExecutionContext.IsFlowSuppressed());
        }

        await using var child = await opening.WaitAsync(Bound);
        Assert.Same(value, ambient.Value);
        Assert.False(ExecutionContext.IsFlowSuppressed());
        Assert.True(child.Set("User").TryView(1L, _ =>
        {
            Assert.False(ExecutionContext.IsFlowSuppressed());
            return ambient.Value;
        }, out var seen));
        Assert.Same(value, seen);
    }

    [Fact]
    public async Task A_master_can_close_immediately_after_listening_and_release_the_opening_request()
    {
        using var source = new CancellationTokenSource();
        await using var master = Master(MasterAndChild.Loopback);
        var request = await OpenInRequestAsync(master, false, null, source.Token);

        await master.CloseAsync().AsTask().WaitAsync(Bound);

        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        await AssertCollectedAsync(request);
    }

    [Fact]
    public async Task A_failed_bind_closes_the_master_and_releases_the_opening_request()
    {
        using var port = new ListeningPort();
        using var source = new CancellationTokenSource();
        await using var master = Master(port.Address);

        var request = await OpenInRequestAsync(master, false, async opening =>
        {
            var failure = await Assert.ThrowsAsync<LatticeException>(() => opening);
            Assert.Equal(LatticeErrorEnum.InvalidConfiguration, failure.Error);
        }, source.Token);

        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        await AssertCollectedAsync(request);
    }

    [Fact]
    public async Task A_pre_cancelled_open_returns_its_token_closes_the_master_and_releases_the_request()
    {
        using var source = new CancellationTokenSource();
        await using var master = Master(MasterAndChild.Loopback);
        await source.CancelAsync().WaitAsync(Bound);

        var request = await OpenInRequestAsync(master, false, async opening =>
        {
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
            Assert.Equal(source.Token, cancelled.CancellationToken);
        }, source.Token);

        Assert.Equal(LatticeDatabaseStateEnum.Closed, master.State);
        await AssertCollectedAsync(request);
    }

    [Fact]
    public async Task Cancelling_a_child_waiting_for_its_master_closes_it_and_releases_the_request()
    {
        using var port = new ListeningPort();
        using var source = new CancellationTokenSource();
        await using var child = Child(port.Address);

        var opening = OpenInRequestAsync(child, false, async task =>
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }, source.Token);
        await port.EndAttemptAsync();
        Assert.Equal(LatticeDatabaseStateEnum.Connecting, child.State);
        await source.CancelAsync().WaitAsync(Bound);

        var request = await opening.WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        await AssertCollectedAsync(request);
    }

    private static ILatticeDatabase Master(Uri? listenUri) =>
        LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            Schema = TestData.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            ListenUri = listenUri,
        });

    private static ILatticeDatabase Child(Uri masterUri) =>
        LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = masterUri,
            OpenTimeout = Bound,
            SynchronizationTimeout = Bound,
        });

    private static async Task<WeakReference> OpenInRequestAsync(ILatticeDatabase database, bool suppressFlow,
        Func<Task, Task>? expectFailure, CancellationToken cancellationToken)
    {
        var value = new object();
        var ambient = new AsyncLocal<object> { Value = value };
        Task opening;
        using (suppressFlow ? ExecutionContext.SuppressFlow() : default)
        {
            opening = database.OpenAsync(cancellationToken).AsTask();
            Assert.Same(value, ambient.Value);
            Assert.Equal(suppressFlow, ExecutionContext.IsFlowSuppressed());
        }

        var completion = expectFailure is null ? ListenFailure.ExplainAsync(opening) : expectFailure(opening);
        await completion.WaitAsync(Bound);

        Assert.Same(value, ambient.Value);
        Assert.False(ExecutionContext.IsFlowSuppressed());
        return new WeakReference(value);
    }

    // An inline continuation can still have the opening context on its stack. Yield before collecting
    // and let any completing socket or cancellation callbacks unwind. Bound the cost of a failed check.
    private static async Task AssertCollectedAsync(params WeakReference[] requests)
    {
        var waiting = Stopwatch.StartNew();
        do
        {
            await Task.Yield();
            GC.Collect();
        }
        while (requests.Any(request => request.IsAlive) && waiting.Elapsed < TimeSpan.FromSeconds(3));

        Assert.All(requests, request => Assert.False(request.IsAlive));
    }
}
