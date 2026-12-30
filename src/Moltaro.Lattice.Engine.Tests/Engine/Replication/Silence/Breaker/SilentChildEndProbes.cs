using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.ChildSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// What others wait for when a child is ended for its silence, and what that end leaves
// (docs/design/milestone-1-engine-contract.md, "A connection on the master").
// The clock of the operations is apart from that of the silence: a request for a lock is seen by the timer it arms there.
public sealed class SilentChildEndProbes
{
    // A shared request behind a waiting exclusive one waits for it, although the holder is shared too.
    [Fact]
    public async Task The_waiting_request_of_a_silent_child_leaves_the_line_and_the_one_behind_it_is_granted()
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema),
            new EngineTestInputs { ChildSilenceTime = silence, OperationTime = operations });
        await using var link = SeveredLink.Start(master.ListenUri!);
        await using var silent = await OpenStandingStillAsync(link.Address);
        await MasterWaitsAsync(silence);
        await using var holder = await master.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        var asking = await QueueAsync(silent, operations);
        await MasterWaitsAsync(silence);
        link.Sever();
        var behind = await QueueAsync(master, operations, shared: true);

        PassAllButATick(silence, SilenceTimeout);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(behind.IsCompleted);
        PassTheLastTick(silence);

        await BoundedWait.ForAsync(behind, "The shared request behind that of the silent child");
        await (await behind).DisposeAsync().AsTask().WaitAsync(Bound);
        link.HealToChild();
        await ErrorAsync(asking, LatticeErrorEnum.Unavailable);
    }

    // Three children fall silent together. Each holds the name shared and has a write that the master has accepted; the
    // first is in the hands of the persistence, the others wait for the next group.
    [Fact]
    public async Task Several_children_that_fall_silent_together_keep_a_lock_until_the_last_of_their_writes_has_settled()
    {
        var silence = new ControlledTime();
        var operations = new ControlledTime();
        var storage = new HeldPersistence();
        var accepted = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs
        {
            ChildSilenceTime = silence,
            OperationTime = operations,
            Persistence = storage,
            AfterForwardedRegistration = (_, _) => Interlocked.Increment(ref accepted),
        });
        var links = new List<SeveredLink>();
        var children = new List<EngineDatabase>();
        try
        {
            var writes = new List<Task>();
            for (var index = 0; index < 3; index++)
            {
                links.Add(SeveredLink.Start(master.ListenUri!));
                children.Add(await OpenStandingStillAsync(links[index].Address));
            }

            await MasterWaitsAsync(silence, children: 3);
            for (var index = 0; index < 3; index++)
            {
                await children[index].Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
                writes.Add(children[index].Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(index, 8)).AsTask());
                await Eventually.HoldsAsync(() => Volatile.Read(ref accepted) == index + 1, "The master did not accept the write.");
            }

            var first = await storage.NextAsync();
            await MasterWaitsAsync(silence, children: 3);
            links.ForEach(link => link.Sever());
            var waiting = await QueueAsync(master, operations);
            Advance(silence, SilenceTimeout);
            await MasterServesAsync(master, children: 0);
            Assert.False(waiting.IsCompleted);

            first.Release();
            await Eventually.HoldsAsync(() => master.Set<PieceSchema.Piece>().Get(0L) is not null, "The first write did not publish.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Assert.False(waiting.IsCompleted, "The lock passed on before the writes of the other two holders had settled.");

            storage.ReleaseAll();
            await using var next = await waiting.WaitAsync(Bound);
            Assert.All(Enumerable.Range(0, 3), index => Assert.NotNull(master.Set<PieceSchema.Piece>().Get((long)index)));
            Assert.Equal(3UL, master.Position.Sequence);
            links.ForEach(link => link.HealToChild());
            foreach (var write in writes)
            {
                await ErrorAsync(write, LatticeErrorEnum.IndeterminateOutcome);
            }
        }
        finally
        {
            storage.ReleaseAll();
            foreach (var child in children)
            {
                await child.DisposeAsync().AsTask().WaitAsync(Bound);
            }

            foreach (var link in links)
            {
                await link.DisposeAsync();
            }
        }
    }

    // The memory of the master is full, and one child holds a part of it with a request it never finishes.
    [Fact]
    public async Task The_end_of_a_silent_child_gives_the_memory_of_its_unfinished_request_to_the_child_that_waits_for_it()
    {
        var silence = new ControlledTime();
        var taken = 0;
        await using var master = await LoadedPeer.OpenMasterAsync(MasterOptions(MarkedRoot.Schema, memoryLimit: 16L * InstanceBudget.Segment), new EngineTestInputs
        {
            ChildSilenceTime = silence,
            DisableBackgroundMaintenance = true,
            ObserveMasterRequestFrame = _ => Interlocked.Increment(ref taken),
        });
        var handshake = await Handshake.RecordSettledAsync(master);
        using var silent = await LoadedPeer.ConnectAsync(master, handshake);
        using var other = await LoadedPeer.ConnectAsync(master, handshake);
        await ConfirmTheirLoadsAsync(master, silence, silent, other);
        var frames = silent.RequestFrames(1, silent.UpsertOfCode(), framePayload: 8, firstPayload: ForwardPayload.FirstRequestPayload);
        foreach (var frame in frames.SkipLast(1))
        {
            await silent.Peer.SendAsync(frame);
        }

        await Eventually.HoldsAsync(() => Volatile.Read(ref taken) == frames.Count - 1, "The master did not take the unfinished request.");
        await MasterWaitsAsync(silence, children: 2);

        using (LoadRoom.Leave(master, 0))
        {
            await other.SendRequestAsync(1, other.UpsertOfCode());

            await Eventually.HoldsAsync(() => master.Budget.HasWaiter, "The request of the other child did not come to wait for memory.");
            PassAllButATick(silence, SilenceTimeout);
            Assert.True(master.Budget.HasWaiter);
            PassTheLastTick(silence);
            await MasterServesAsync(master, children: 1);
            await Eventually.HoldsAsync(() => !master.Budget.HasWaiter, "The memory of the silent child did not go to the child that waits.");
        }

        var reply = await other.ReceiveReplyOrTheEndAsync(1);
        Assert.True(reply is not null, "The master ended the child that waited for memory.");
        Assert.False(await silent.Peer.EndedInOrderAsync());
    }

    // The network takes no byte in either direction while the master sends a large change.
    [Fact]
    public async Task A_child_ended_for_its_silence_while_the_master_sends_to_it_leaves_no_charge_no_timer_and_no_connection()
    {
        var silence = new ControlledTime();
        var sends = new ControlledTime();
        var allocator = new CountingNativeAllocator();
        await using var master = await ReplicationNodes.OpenMasterAsync(MasterOptions(PieceSchema.Schema), new EngineTestInputs
        {
            ChildSilenceTime = silence,

            // Apart, to count the timers of the sender alone.
            SilenceTime = sends,
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
        });
        await using var link = HeldLink.Start(master.ListenUri!);
        await using var child = await OpenStandingStillAsync(link.Address);
        await MasterWaitsAsync(silence);
        var weak = ConnectionProbe.Weak(master);
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Patterned(1, 8 * 1024 * 1024));
        await link.HeldAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await MasterWaitsAsync(silence);
        var stale = silence.QueueNotification();

        Advance(silence, SilenceTimeout);
        await MasterServesAsync(master, children: 0);
        stale();

        Assert.Equal(0, silence.LiveTimers);
        Assert.Equal(0, sends.LiveTimers);
        await Eventually.HoldsAsync(() => ConnectionProbe.NoneHeld(master), "The master still holds an array of the ended connection.");
        HeldInventory.ExpectAtRest(master, allocator);
        ConnectionProbe.ExpectCollected(weak);
    }

    private static Task<EngineDatabase> OpenStandingStillAsync(Uri address) =>
        ReplicationNodes.OpenChildAsync(ChildOptions(address), new EngineTestInputs { Time = new StillTime() });
}
