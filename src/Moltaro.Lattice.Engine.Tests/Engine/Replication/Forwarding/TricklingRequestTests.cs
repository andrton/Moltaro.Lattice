using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// How long a master keeps the parts of a request that is not whole: as long as its call had left when the master took
// its first frame, which carries that time. Then the call has ended on its child, and the master ends the connection. A
// child made by hand (LoadedPeer) sends the frames. One clock, which only the test moves, is that of the operations, of
// the delivery and of the silence of children on the master.
public sealed class TricklingRequestTests
{
    // Less than the time after which the master ends a child for its silence.
    private static readonly TimeSpan TimeLeft = TimeSpan.FromSeconds(10);

    // The end comes with the resolution of the engine's timers: none is armed for less (PeerDeadline.TimerDelay).
    private static readonly TimeSpan TimerResolution = TimeSpan.FromMilliseconds(1);

    // The least payload of a frame that holds the announced length and the head of a request.
    private const int FirstFrame = sizeof(ulong) + ForwardPayload.HeadLength;

    // The last byte that came does not move the end. The charge of the parts goes with the connection.
    [Fact]
    public async Task A_request_that_is_not_whole_when_the_time_of_its_call_is_up_ends_the_connection_within_a_millisecond_and_not_a_tick_before()
    {
        await using var nodes = await TricklingNodes.OpenAsync();
        var frames = nodes.Child.RequestFrames(1, nodes.Child.UpsertOfCode(), framePayload: FirstFrame, timeLeft: TimeLeft);
        Assert.True(frames.Count >= 3, "The request does not have enough frames.");
        await nodes.SendTakenAsync(frames[0]);

        await nodes.PassAllButATickAsync(TimeLeft);
        await nodes.SendTakenAsync(frames[1]);
        await nodes.PassTheEndAsync();

        await nodes.EndedAsync();
        Assert.Equal(nodes.RevisionBefore, LoadedPeer.RevisionOfCode(nodes.Master));
        await Eventually.HoldsAsync(() => nodes.Master.Budget.Charged == nodes.ChargedBefore,
            () => $"The master holds {nodes.Master.Budget.Charged} bytes, and held {nodes.ChargedBefore} before the child connected.");
        ExpectAtRest(nodes.Master, nodes.Allocator);
    }

    // More than one piece of the memory the master takes for a request, in more than a thousand frames.
    [Fact]
    public async Task A_large_request_in_many_parts_that_is_whole_a_tick_before_the_time_of_its_call_is_up_is_executed()
    {
        await using var nodes = await TricklingNodes.OpenAsync();
        var body = ForwardPayload.BatchRequest([.. Enumerable.Range(0, 4_000).Select(place =>
            (ForwardPayload.Delete, MarkedRoot.TypeId, ForwardPayload.KeyOf(place == 0 ? "code" : $"absent{place}"), Array.Empty<byte>()))]);
        var frames = nodes.Child.RequestFrames(1, body, framePayload: FirstFrame, timeLeft: TimeLeft);
        Assert.InRange(frames.Count, 1_000, int.MaxValue);
        await nodes.SendTakenAsync([.. frames.SkipLast(1)]);

        await nodes.PassAllButATickAsync(TimeLeft);
        await nodes.SendTakenAsync(frames[^1]);

        Assert.Null((await nodes.Child.ReceiveReplyAsync(1)).Refusal);
        Assert.Null(LoadedPeer.RevisionOfCode(nodes.Master));
    }

    // The second request begins half of the time after the first, which was whole at once.
    [Fact]
    public async Task The_time_of_one_request_does_not_end_the_next()
    {
        await using var nodes = await TricklingNodes.OpenAsync();
        await nodes.SendTakenAsync([.. nodes.Child.RequestFrames(1, nodes.Child.UpsertOfCode(), framePayload: FirstFrame, timeLeft: TimeLeft)]);
        Assert.Null((await nodes.Child.ReceiveReplyAsync(1)).Refusal);

        nodes.Pass(TimeLeft / 2);
        var second = nodes.Child.RequestFrames(2, LoadedPeer.DeleteOfCode(), framePayload: FirstFrame, timeLeft: TimeLeft);
        await nodes.SendTakenAsync(second[0]);
        await nodes.PassAllButATickAsync(TimeLeft);
        await nodes.SendTakenAsync([.. second.Skip(1)]);

        Assert.Null((await nodes.Child.ReceiveReplyAsync(2)).Refusal);
        Assert.Null(LoadedPeer.RevisionOfCode(nodes.Master));
    }

    // The master has no memory for the first frame at first and reads nothing meanwhile. The memory comes before half of the
    // time is up, at which the master would give the request up. The call goes on without it.
    [Fact]
    public async Task A_pause_of_the_master_for_memory_does_not_move_the_end_of_the_request()
    {
        await using var nodes = await TricklingNodes.OpenAsync();
        var frames = nodes.Child.RequestFrames(1, nodes.Child.UpsertOfCode(), framePayload: FirstFrame, timeLeft: TimeLeft);
        using (LoadRoom.Leave(nodes.Master, 0))
        {
            await nodes.Child.Peer.SendAsync(frames[0]);
            await Eventually.HoldsAsync(() => nodes.Master.Budget.HasWaiter, "The request does not wait for memory.");
            nodes.Pass(TimeLeft / 4);
            Assert.Equal(0, nodes.Taken);
        }

        await nodes.TakenAsync(1);
        await nodes.PassAllButATickAsync(TimeLeft - (TimeLeft / 4));
        await nodes.SendTakenAsync(frames[1]);
        await nodes.PassTheEndAsync();

        await nodes.EndedAsync();
        Assert.Equal(nodes.RevisionBefore, LoadedPeer.RevisionOfCode(nodes.Master));
    }

    // No memory comes for it within half of the time, so it is refused then, and the master reads past its rest.
    [Fact]
    public async Task A_request_that_was_given_up_ends_the_connection_too_when_its_rest_has_not_come_in_time()
    {
        await using var nodes = await TricklingNodes.OpenAsync();
        var frames = nodes.Child.RequestFrames(1, nodes.Child.UpsertOfCode(), framePayload: FirstFrame, timeLeft: TimeLeft);
        using (LoadRoom.Leave(nodes.Master, 0))
        {
            await nodes.Child.Peer.SendAsync(frames[0]);
            await Eventually.HoldsAsync(() => nodes.Master.Budget.HasWaiter, "The request does not wait for memory.");
            nodes.Pass(TimeLeft / 2);
            await nodes.TakenAsync(1);
        }

        Assert.Equal(LatticeErrorEnum.Unavailable, (await nodes.Child.ReceiveReplyAsync(1)).Refusal?.Error);
        await nodes.PassAllButATickAsync(TimeLeft / 2);
        await nodes.SendTakenAsync(frames[1]);
        await nodes.PassTheEndAsync();

        await nodes.EndedAsync();
        Assert.Equal(nodes.RevisionBefore, LoadedPeer.RevisionOfCode(nodes.Master));
    }

    // Its head says how long the master may wait for the rest, so it cannot come in parts itself.
    [Theory]
    [InlineData(8, false)]
    [InlineData(FirstFrame - 1, false)]
    [InlineData(FirstFrame, true)]
    public async Task A_request_whose_first_frame_does_not_hold_its_head_ends_the_connection(int framePayload, bool taken)
    {
        await using var nodes = await TricklingNodes.OpenAsync();
        var frames = nodes.Child.RequestFrames(1, nodes.Child.UpsertOfCode(), framePayload: framePayload, timeLeft: TimeLeft);
        if (taken)
        {
            await nodes.SendTakenAsync([.. frames]);
            Assert.Null((await nodes.Child.ReceiveReplyAsync(1)).Refusal);
            Assert.NotEqual(nodes.RevisionBefore, LoadedPeer.RevisionOfCode(nodes.Master));
            return;
        }

        await nodes.Child.Peer.SendAsync(frames[0]);

        await nodes.EndedAsync();
        Assert.Equal(nodes.RevisionBefore, LoadedPeer.RevisionOfCode(nodes.Master));
    }

    // A master on the clock of the test, and one child made by hand that has loaded it.
    private sealed class TricklingNodes : IAsyncDisposable
    {
        private readonly ControlledTime _time = new();

        private int _taken;

        public EngineDatabase Master { get; private set; } = null!;

        public LoadedPeer Child { get; private set; } = null!;

        public CountingNativeAllocator Allocator { get; } = new();

        // The frames of requests the master has taken in.
        public int Taken => Volatile.Read(ref _taken);

        // Of the master before the child connected.
        public long ChargedBefore { get; private set; }

        public LatticeRevision? RevisionBefore { get; private set; }

        public static async Task<TricklingNodes> OpenAsync()
        {
            var nodes = new TricklingNodes();
            nodes.Master = await LoadedPeer.OpenMasterAsync(
                ChildSilence.MasterOptions(MarkedRoot.Schema, memoryLimit: ForwardingNodes.Limit),
                new EngineTestInputs
                {
                    OperationTime = nodes._time,
                    DeliveryTime = nodes._time,
                    ChildSilenceTime = nodes._time,
                    Allocator = nodes.Allocator,
                    DisableBackgroundMaintenance = true,
                    ObserveMasterRequestFrame = _ => Interlocked.Increment(ref nodes._taken),
                });
            try
            {
                var handshake = await Handshake.RecordSettledAsync(nodes.Master);
                nodes.ChargedBefore = nodes.Master.Budget.Charged;
                nodes.RevisionBefore = LoadedPeer.RevisionOfCode(nodes.Master);
                nodes.Child = await LoadedPeer.ConnectAsync(nodes.Master, handshake);
                return nodes;
            }
            catch
            {
                await nodes.DisposeAsync();
                throw;
            }
        }

        public void Pass(TimeSpan time)
        {
            _time.Advance(time);
            _time.DeliverDueTimers();
        }

        // The time the request has left passes but for a tick, once the master waits for its next frame: it counts a frame
        // as taken before that.
        public Task PassAllButATickAsync(TimeSpan left) => _time.AdvanceOnceArmedAsync(left, left - Tick);

        // From a tick before the time of the request is up.
        public Task PassTheEndAsync() => _time.AdvanceOnceArmedAsync(TimerResolution, Tick + TimerResolution);

        // Sends the frames and waits until the master has taken them in: it still serves the child.
        public async Task SendTakenAsync(params WireFrame[] frames)
        {
            var before = Taken;
            await Child.Peer.SendBytesAsync(frames.SelectMany(frame => frame.Bytes).ToArray(), completedFrames: frames.Length);
            await TakenAsync(before + frames.Length);
        }

        public Task TakenAsync(int frames) =>
            Eventually.HoldsAsync(() => Taken == frames, () => $"The master took {Taken} frames of requests, not {frames}.");

        public Task EndedAsync() =>
            Eventually.HoldsAsync(() => ConnectionProbe.Count(Master) == 0, "The master still serves the child whose request is not whole.");

        public async ValueTask DisposeAsync()
        {
            Child?.Dispose();
            await Master.DisposeAsync().AsTask().WaitAsync(TestWait.Bound);
        }
    }
}
