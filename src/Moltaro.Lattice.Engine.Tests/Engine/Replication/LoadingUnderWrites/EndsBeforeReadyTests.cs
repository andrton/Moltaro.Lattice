using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites;

// Every end of a child between LoadEnd and Ready, when it already gives signs of life. Its sender ends before what it uses
// goes, and nothing of it is left: no timer, no memory, and no second sender beside that of the connection after it.
public sealed class EndsBeforeReadyTests
{
    private readonly CountingNativeAllocator _memory = new();

    // The child has everything by then, so nothing but the close ends its load.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_closed_during_the_build_closes_after_it_and_leaves_no_timer_and_no_memory(bool again)
    {
        await using var nodes = await BuildingChild.OpenAsync(again, new BuildingSetup { ChildMemory = _memory });
        await nodes.FirstSignOfLifeAsync();

        var closing = Task.Run(() => nodes.Child.CloseAsync().AsTask());
        await Eventually.HoldsAsync(() => nodes.Child.State == LatticeDatabaseStateEnum.Closed, "The close did not begin.");
        Assert.False(closing.IsCompleted, "The close did not wait for the build.");
        nodes.Release();

        await BoundedWait.ForAsync(closing, "The close of the child");
        if (!again)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nodes.Opening.WaitAsync(Bound));
        }

        ExpectNothingLeft(nodes);
    }

    [Fact]
    public async Task An_open_cancelled_during_the_build_ends_after_it_and_leaves_no_timer_and_no_memory()
    {
        using var cancellation = new CancellationTokenSource();
        await using var nodes = await BuildingChild.OpenAsync(again: false, new BuildingSetup
        {
            ChildMemory = _memory,
            Cancellation = cancellation.Token,
            SecondChange = frame => frame,
        });
        await nodes.FirstSignOfLifeAsync();

        await cancellation.CancelAsync();
        nodes.Release();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nodes.Opening.WaitAsync(Bound));
        ExpectNothingLeft(nodes);
    }

    // The connection is lost before the last change, that change is not valid, or the child itself fails.
    [Theory]
    [InlineData("lost", LatticeErrorEnum.Unavailable)]
    [InlineData("invalid", LatticeErrorEnum.Unavailable)]
    [InlineData("defect", null)]
    public async Task An_open_that_fails_during_the_build_leaves_no_timer_and_no_memory(string failure, LatticeErrorEnum? error)
    {
        await using var nodes = await OpenFailingAsync(again: false, failure);

        nodes.Release();

        if (error is { } expected)
        {
            await ErrorAsync(nodes.Opening, expected);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => nodes.Opening.WaitAsync(Bound));
        }

        ExpectNothingLeft(nodes);
    }

    // As above, and the last one fails when the build is over.
    [Theory]
    [InlineData("lost")]
    [InlineData("invalid")]
    [InlineData("defect")]
    [InlineData("late defect")]
    public async Task A_child_whose_reload_fails_during_the_build_loads_again_and_has_one_sender(string failure)
    {
        await using var nodes = await OpenFailingAsync(again: true, failure);

        nodes.Release();

        await nodes.FollowsAsync();
        Assert.Equal(2, nodes.Loads);
        await Eventually.HoldsAsync(() => nodes.Signs.Time.LiveTimers == 1, () => $"The child that follows its master has {nodes.Signs.Time.LiveTimers} timers of its signs of life.");
        Pieces.ExpectSameAt(nodes.Master, nodes.Child);
        await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);
        ExpectNothingLeft(nodes);
    }

    [Fact]
    public async Task A_child_faulted_after_the_build_because_its_memory_refuses_every_load_gives_no_more_signs_of_life()
    {
        await using var nodes = await BuildingChild.OpenAsync(again: true, new BuildingSetup
        {
            ChildMemory = _memory,
            AfterTheBuild = () => throw new BudgetRefusedException(LatticeLimitEnum.Memory),
        });
        await nodes.FirstSignOfLifeAsync();

        nodes.Release();

        await Eventually.HoldsAsync(() => nodes.Child.State == LatticeDatabaseStateEnum.Faulted, () => $"The child is not Faulted: {Returning.Describe(nodes.Child)}.");
        await Eventually.HoldsAsync(() => nodes.Signs.Time.LiveTimers == 0, "The child still gives signs of life after its fault.");
        await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);
        ExpectNothingLeft(nodes);
    }

    // It needs nothing more of its master, so it becomes Ready with the load it has and comes back like any child.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_that_loses_the_connection_during_the_build_becomes_ready_and_comes_back_without_another_load(bool again)
    {
        await using var nodes = await BuildingChild.OpenAsync(again, new BuildingSetup { ChildMemory = _memory });
        await nodes.FirstSignOfLifeAsync();

        nodes.Link.Cut(refusing: true);
        await Eventually.HoldsAsync(() => nodes.Claims == 1, "The master holds nothing for the loaded child it lost.");
        nodes.Release();
        await nodes.OpenedAsync();
        await Returning.AwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost);

        nodes.Link.Refusing = false;
        await nodes.BackWithOneLoadAsync();
        await Eventually.HoldsAsync(() => nodes.Signs.Time.LiveTimers == 1, () => $"The child that follows its master has {nodes.Signs.Time.LiveTimers} timers of its signs of life.");
        await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);
        ExpectNothingLeft(nodes);
    }

    // The sign of life of the load that fails goes on after it was asked to end, as a send can that the system has taken.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_sender_uses_stays_until_its_last_send_has_ended(bool again)
    {
        var asked = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signs = 0;
        await using var nodes = await BuildingChild.OpenAsync(again, new BuildingSetup { ChildMemory = _memory, ChildSend = SendAsync });
        try
        {
            var native = _memory.Outstanding;
            nodes.GoingOn = () => throw new InvalidOperationException("A defect of the child.");
            nodes.Release();
            var socket = await asked.Task.WaitAsync(Bound);

            // Time for what would go too early.
            await Task.Delay(100);
            Assert.False(socket.SafeHandle.IsClosed, "The connection went before the last send over it had ended.");
            Assert.True(_memory.Outstanding >= native, "The load went before the last send of its child had ended.");
            Assert.Equal((again, 1), (nodes.Opening.IsCompleted, nodes.Loads));
        }
        finally
        {
            ended.TrySetResult();
        }

        if (again)
        {
            await nodes.FollowsAsync();
            Assert.Equal(2, nodes.Loads);
            await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => nodes.Opening.WaitAsync(Bound));
        }

        ExpectNothingLeft(nodes);

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            // Each load has one, and the first load of a child that loads again is not the one that fails.
            if (WireFrame.TryTake(bytes.Span, out var frame) && frame.Kind == FrameKindEnum.Heartbeat && signs++ == (again ? 1 : 0))
            {
                await using var asking = cancellationToken.Register(() => asked.TrySetResult(socket));
                await ended.Task.WaitAsync(Bound, CancellationToken.None);
            }

            return await socket.SendAsync(bytes, SocketFlags.None, cancellationToken);
        }
    }

    // The first load that is held fails so, and every later one is good.
    private async Task<BuildingChild> OpenFailingAsync(bool again, string failure)
    {
        var fails = true;
        var nodes = await BuildingChild.OpenAsync(again, new BuildingSetup
        {
            ChildMemory = _memory,
            SecondChange = frame => failure switch
            {
                "lost" when Once() => null,
                "invalid" when Once() => frame.WithPayload(frame.Payload.AsSpan(0, frame.Payload.Length / 2)),
                _ => frame,
            },
            AfterTheBuild = () =>
            {
                if (failure == "late defect" && Once())
                {
                    throw new InvalidOperationException("A defect of the child.");
                }
            },
        });
        if (failure == "defect")
        {
            nodes.GoingOn = () => throw new InvalidOperationException("A defect of the child.");
        }

        await nodes.FirstSignOfLifeAsync();
        if (failure == "lost")
        {
            nodes.Link.Cut();
        }

        return nodes;

        bool Once() => Interlocked.Exchange(ref fails, false);
    }

    private void ExpectNothingLeft(BuildingChild nodes)
    {
        Assert.Equal((0, 0), (nodes.Signs.Time.LiveTimers, nodes.ChildTime.LiveTimers));
        _memory.ExpectEverythingReturned();
        Assert.Equal(0, nodes.Child.Budget.Charged);
    }
}
