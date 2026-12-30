using Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.Replication.Locks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

// What becomes of the locks and the accepted writes of a child whose bytes stop although its connection never ends
// (docs/decisions/advisory-locks.md). The master is idle but for the children, whose own clocks stand still unless a
// test moves them, so that nothing but the master's wait for the silent child can end its connection. The clock of the
// operations is apart: a request for a lock is seen by the timer it arms there, and keeps its time while the silence passes.
public sealed class SilentChildLockTests
{
    [Fact]
    public async Task The_exclusive_lock_of_a_child_whose_bytes_stop_passes_to_a_waiting_child_at_the_timeout_and_not_a_tick_before()
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(ChildSilence.MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, OperationTime = operations });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var silent = await OpenStandingStillAsync(link.Address);
        await using var other = await OpenStandingStillAsync(master.ListenUri!);
        await ChildSilence.MasterWaitsAsync(silence, children: 2);
        await using var held = await silent.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        link.Hold();
        await ChildSilence.MasterWaitsAsync(silence, children: 2);

        // The request of the other child begins the wait for that child again; the silent one has an interval less.
        Advance(silence, ChildSilence.Interval);
        var waiting = await QueueAsync(other, operations);
        await ChildSilence.MasterWaitsAsync(silence);

        ChildSilence.PassAllButATick(silence, ChildSilence.SilenceTimeout - ChildSilence.Interval);
        Assert.False(waiting.IsCompleted);
        Assert.False(held.LockLostToken.IsCancellationRequested);
        Assert.Equal(LatticeConnectionStateEnum.Connected, silent.GetLocalStatus().Connection);

        ChildSilence.PassTheLastTick(silence);
        await BoundedWait.ForAsync(waiting, "The wait for the lock of the silent child");
        await using var next = await waiting;
        await DisconnectedAsync(silent);
        Assert.True(held.LockLostToken.IsCancellationRequested);
        Assert.False(next.LockLostToken.IsCancellationRequested);
        Assert.Equal(LatticeConnectionStateEnum.Connected, other.GetLocalStatus().Connection);
    }

    // The child is made by hand: it holds the lock and stops in the middle of a request, with its last whole frame or
    // with a part of the next one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_that_stops_in_the_middle_of_a_request_loses_its_lock_at_the_timeout_and_what_it_was_charged_returns(bool insideAFrame)
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        var taken = 0;
        await using var master = await LoadedPeer.OpenMasterAsync(ChildSilence.MasterOptions(MarkedRoot.Schema), new EngineTestInputs
        {
            ChildSilenceTime = silence,
            OperationTime = operations,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref taken),
        });
        var handshake = await Handshake.RecordSettledAsync(master);
        await using var other = await OpenStandingStillAsync(master.ListenUri!);
        await ChildSilence.MasterWaitsAsync(silence);
        var charged = master.Budget.Charged;
        var timers = silence.LiveTimers;

        using var silent = await LoadedPeer.ConnectAsync(master, handshake);
        await silent.Peer.SendAppliedAsync(master.Position.Sequence);
        await AcquireAsync(silent.Peer);
        await ChildSilence.MasterWaitsAsync(silence, children: 2);
        var connected = master.Budget.Charged;
        var frames = silent.RequestFrames(1, silent.UpsertOfCode(), framePayload: 8, firstPayload: ForwardPayload.FirstRequestPayload);
        var whole = insideAFrame ? frames.Count - 1 : frames.Count - 2;
        foreach (var frame in frames.Take(whole))
        {
            await silent.Peer.SendAsync(frame);
        }

        await Eventually.HoldsAsync(() => Volatile.Read(ref taken) == whole, () => $"The master took {Volatile.Read(ref taken)} frames of the request, not {whole}.");
        await ChildSilence.MasterWaitsAsync(silence, children: 2);

        // The last bytes come an interval later, so that the wait that begins with them is told from the ones before.
        // Then the other child asks, an interval later again.
        Advance(silence, ChildSilence.Interval);
        var last = frames[whole];
        await silent.Peer.SendBytesAsync(insideAFrame ? last.Bytes.AsMemory(..^1) : last.Bytes, completedFrames: insideAFrame ? 0 : 1);
        await ChildSilence.MasterWaitsAsync(silence);
        Advance(silence, ChildSilence.Interval);
        var waiting = await QueueAsync(other, operations);
        await ChildSilence.MasterWaitsAsync(silence);

        ChildSilence.PassAllButATick(silence, ChildSilence.SilenceTimeout - ChildSilence.Interval);
        Assert.False(waiting.IsCompleted);
        Assert.True(master.Budget.Charged > connected, "The incomplete request is not charged.");

        ChildSilence.PassTheLastTick(silence);
        await BoundedWait.ForAsync(waiting, "The wait for the lock of the silent child");
        await (await waiting).DisposeAsync().AsTask().WaitAsync(Bound);
        Assert.False(await silent.Peer.EndedInOrderAsync(), "The master ended the silent child in order, not by a reset.");
        await ChildSilence.MasterServesAsync(master, children: 1);
        await Eventually.HoldsAsync(() => master.Budget.Charged == charged,
            () => $"The master holds a charge of {master.Budget.Charged} bytes, not the {charged} from before the silent child connected.");
        Assert.Equal(timers, silence.LiveTimers);
        Assert.Equal(LatticeConnectionStateEnum.Connected, other.GetLocalStatus().Connection);
    }

    // The child stands still as a process does that the system has stopped: its reader before the socket read after its
    // grant, and its sender with a sign of life at hand. It cannot learn of its loss until it goes on.
    [Fact]
    public async Task A_child_that_goes_on_after_the_timeout_finds_its_lock_lost_and_itself_disconnected()
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        var signs = new SignsOfLife();
        using var reader = new HeldEngineCallback();
        using var sender = new HeldEngineCallback();
        var grantArrives = false;
        var granted = false;
        var freezing = false;
        await using var master = await ReplicationNodes.OpenMasterAsync(ChildSilence.MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, OperationTime = operations });

        // Behind a link the frozen child stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var frozen = await ReplicationNodes.OpenChildAsync(ChildSilence.ChildOptions(link.Address), new EngineTestInputs
        {
            ChildSilenceTime = signs.Time,
            BeforeChildReceiveCompletion = _ =>
            {
                Volatile.Write(ref granted, Volatile.Read(ref grantArrives));
                return ValueTask.CompletedTask;
            },
            BeforeChildSocketRead = () =>
            {
                if (Volatile.Read(ref granted))
                {
                    reader.Hold();
                }
            },
            BeforeChildSendAdmission = bytes =>
            {
                signs.Sending(bytes);
                if (Volatile.Read(ref freezing))
                {
                    sender.Hold();
                }
            },
        });
        await using var other = await OpenStandingStillAsync(master.ListenUri!);
        await ChildSilence.MasterWaitsAsync(silence, children: 2);

        try
        {
            // The master is idle, so the next bytes the child receives are its grant.
            Volatile.Write(ref grantArrives, true);
            await using var held = await frozen.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            await reader.ReachedAsync();
            await signs.CountFromTheLastSendAsync();
            Volatile.Write(ref freezing, true);

            // The timer may run the sender on the thread that delivers it, which then stands still with it.
            var beating = Task.Run(() => Advance(signs.Time, ChildSilence.Interval));
            await BoundedWait.ForAsync(sender.ReachedAsync(), "The wait for the sign of life of the child");
            await ChildSilence.MasterWaitsAsync(silence, children: 2);

            Advance(silence, ChildSilence.Interval);
            var waiting = await QueueAsync(other, operations);
            await ChildSilence.MasterWaitsAsync(silence);
            Advance(silence, ChildSilence.SilenceTimeout - ChildSilence.Interval);
            await BoundedWait.ForAsync(waiting, "The wait for the lock of the frozen child");
            await using var next = await waiting;
            Assert.False(held.LockLostToken.IsCancellationRequested);
            Assert.Equal(LatticeConnectionStateEnum.Connected, frozen.GetLocalStatus().Connection);
            Assert.False(reader.HasContinued || sender.HasContinued, "The child went on by itself.");

            sender.Release();
            reader.Release();
            await DisconnectedAsync(frozen);
            Assert.True(held.LockLostToken.IsCancellationRequested);
            Assert.False(next.LockLostToken.IsCancellationRequested);
            await beating.WaitAsync(Bound);
        }
        finally
        {
            sender.Release();
            reader.Release();
        }
    }

    [Fact]
    public async Task The_lock_of_a_silent_child_waits_for_its_accepted_write_and_the_next_child_reads_what_it_wrote()
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        var storage = new HeldPersistence();
        await using var master = await ReplicationNodes.OpenMasterAsync(ChildSilence.MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, OperationTime = operations, Persistence = storage });
        await using var link = HeldChildLink.Start(master.ListenUri!);
        await using var silent = await OpenStandingStillAsync(link.Address);
        await using var other = await OpenStandingStillAsync(master.ListenUri!);
        await ChildSilence.MasterWaitsAsync(silence, children: 2);
        try
        {
            await using var held = await silent.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
            var writing = silent.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await storage.NextAsync();
            link.Hold();
            await ChildSilence.MasterWaitsAsync(silence, children: 2);
            Advance(silence, ChildSilence.Interval);
            var waiting = await QueueAsync(other, operations);
            await ChildSilence.MasterWaitsAsync(silence);

            Advance(silence, ChildSilence.SilenceTimeout - ChildSilence.Interval);
            await ChildSilence.MasterServesAsync(master, children: 1);
            await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
            Assert.True(held.LockLostToken.IsCancellationRequested);
            Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
            Assert.False(waiting.IsCompleted);
            Assert.Null(master.Set<PieceSchema.Piece>().Get(1L));

            storage.ReleaseAll();
            await BoundedWait.ForAsync(waiting, "The wait for the lock of the silent child after its write had settled");
            await using var next = await waiting;
            Assert.NotNull(other.Set<PieceSchema.Piece>().Get(1L));
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    // A child that sends no sign of life by its own clock, which stands still.
    private static Task<EngineDatabase> OpenStandingStillAsync(Uri address) =>
        ReplicationNodes.OpenChildAsync(ChildSilence.ChildOptions(address), new EngineTestInputs { Time = new StillTime() });

    private static async Task AcquireAsync(Peer peer)
    {
        var payload = new byte[64];
        var length = LockCodec.Write(payload, new LockRequest(LockRequestKindEnum.Acquire, 1, Team, LatticeLockModeEnum.Exclusive, TimeSpan.Zero));
        await peer.SendAsync(WireFrame.Make(Request, flags: 0, correlationId: 0, peer.NextStreamSequence, payload[..length]));
        var reply = (await peer.ReceiveUntilAsync(frame => frame.Kind == Reply))[^1];
        Assert.True(IsReply(reply, LockReplyKindEnum.Granted), "The master did not grant the lock to the child made by hand.");
    }
}
