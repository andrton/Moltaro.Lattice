using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// An idle child receives its heartbeat within its interval whatever a write on the master holds
// (docs/design/milestone-1-engine-contract.md, "Heartbeats"): no send to a child waits for the lock of the writes.
// The write that holds it revokes an expired claim at its publication, or the tail's timer after it; nothing is lost
// or applied twice. The master's senders and the children's silence run on clocks of the test,
// apart from the clock of the generation or of the claim that comes due while the write is held.
public sealed class HeldWriteHeartbeatProbes
{
    private static readonly TimeSpan Interval = DefaultInterval;

    private static readonly TimeSpan SlowPeerTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Idle_children_receive_a_heartbeat_in_each_of_four_intervals_while_a_write_is_held_across_a_generation_boundary_and_their_silence_never_comes_due(int children)
    {
        var operation = new ControlledTime();
        var sending = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            OperationTime = operation,
            SilenceTime = sending,
        });
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var links = new List<IdleLink>();
        try
        {
            for (var index = 0; index < children; index++)
            {
                links.Add(await IdleLink.OpenAsync(master, DefaultTimeout));
            }

            using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
            var writing = OwnThread.Run(() => OwnThread.Wait(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8))));
            await held.ReachedAsync();
            operation.Advance(WriteCoordinator.GenerationDuration);

            await ExpectHeartbeatsWhileHeldAsync(sending, links);

            Assert.False(held.HasContinued, "The write went on before the test let it.");
            held.Release();
            var write = await writing.WaitAsync(Bound);

            var next = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));
            Assert.True(next.OperationId.Generation > first.OperationId.Generation, "The generation did not advance once the write was let go.");
            foreach (var link in links)
            {
                await Eventually.AtAsync(link.Child, next.Position);
                Assert.Equal(master.Position, link.Child.Position);
                Assert.Equal(3, Pieces(link.Child));
                Assert.Equal(LatticeConnectionStateEnum.Connected, link.Child.GetLocalStatus().Connection);
                Assert.True(link.Received(FrameKindEnum.Generation) > 0, "The child never received the generation advanced after the held write.");
            }

            Assert.True(write.Position.Sequence < next.Position.Sequence);
        }
        finally
        {
            foreach (var link in links)
            {
                await link.DisposeAsync();
            }
        }
    }

    // The child's load holds at its first Blocks frame while the write takes the lock and the generation is due; then
    // its capture ends under the lock, after the write. The master's next write advances the generation before it is
    // published, so a child that has applied it has read that generation before it forwards its own write.
    [Fact]
    public async Task A_child_whose_load_ends_while_a_write_is_held_across_a_generation_boundary_loads_the_write_once_and_takes_the_new_generation_while_an_idle_child_receives_its_heartbeats()
    {
        var operation = new ControlledTime();
        var sending = new ControlledTime();
        var holdLoad = 0;
        var loadHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letLoadGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            OperationTime = operation,
            SilenceTime = sending,
            BeforeMasterSend = async (bytes, _) =>
            {
                if (WireFrame.TryTake(bytes.Span, out var frame) && frame.Kind == FrameKindEnum.Blocks &&
                    Interlocked.CompareExchange(ref holdLoad, 0, 1) == 1)
                {
                    loadHeld.TrySetResult();
                    await letLoadGo.Task.WaitAsync(Bound);
                }
            },
        });
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var idle = await IdleLink.OpenAsync(master, DefaultTimeout);

        Volatile.Write(ref holdLoad, 1);
        // The open outlasts the bound: the load ends only once the write is let go, also when the probe fails first.
        var loading = ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound),
            new EngineTestInputs { Time = new StillTime() }, ReplicationNodes.BeyondTheBound);
        EngineDatabase? loaded = null;
        try
        {
            await loadHeld.Task.WaitAsync(Bound);
            using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
            var writing = OwnThread.Run(() => OwnThread.Wait(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8))));
            await held.ReachedAsync();
            operation.Advance(WriteCoordinator.GenerationDuration);
            letLoadGo.TrySetResult();

            await ExpectHeartbeatsWhileHeldAsync(sending, [idle]);

            Assert.False(held.HasContinued, "The write went on before the test let it.");
            held.Release();
            var write = await writing.WaitAsync(Bound);
            loaded = await loading.WaitAsync(Bound);

            var next = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));
            await Eventually.AtAsync(loaded, next.Position);
            await Eventually.AtAsync(idle.Child, next.Position);
            Assert.True(write.Position.Sequence < next.Position.Sequence);
            Assert.True(next.OperationId.Generation > first.OperationId.Generation, "The generation did not advance once the write was let go.");
            Assert.Equal(3, Pieces(loaded));
            Assert.Equal(3, Pieces(idle.Child));

            var forwarded = await loaded.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(4, 8)).AsTask().WaitAsync(Bound);
            Assert.Equal(next.OperationId.Generation, forwarded.OperationId.Generation);
            await Eventually.AtAsync(idle.Child, forwarded.Position);
            Assert.Equal(4, Pieces(idle.Child));
            Assert.Equal(LatticeConnectionStateEnum.Connected, idle.Child.GetLocalStatus().Connection);
            Assert.Equal(LatticeConnectionStateEnum.Connected, loaded.GetLocalStatus().Connection);
        }
        finally
        {
            letLoadGo.TrySetResult();
            loaded ??= await loading.WaitAsync(Bound);
            await loaded.DisposeAsync();
        }
    }

    // The late child applies nothing, so its change stays in the tail and its claim passes SlowPeerTimeout on the clock
    // of delivery while the write holds the lock; that clock's timer is never delivered, so only the publication can
    // revoke the claim.
    [Fact]
    public async Task A_claim_that_expires_while_a_write_holds_the_lock_is_revoked_by_its_publication_and_the_idle_child_keeps_its_heartbeat_and_the_write()
    {
        await using var nodes = await LateAndIdle.OpenAsync();

        using var held = HeldPublication.Arm(nodes.Master, PublicationPointEnum.BeforePosition);
        var writing = OwnThread.Run(() => OwnThread.Wait(nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8))));
        await held.ReachedAsync();
        await nodes.ExpectHeartbeatWhileHeldAsync();
        Assert.False(held.HasContinued, "The write went on before the test let it.");
        held.Release();
        var write = await writing.WaitAsync(Bound);

        await nodes.ExpectLateRevokedAsync();
        await Eventually.AtAsync(nodes.Idle, write.Position);
        Assert.Equal(2, Pieces(nodes.Idle));
        await nodes.ExpectLateEndedWithoutHarmAsync();
    }

    // As above, but the lock is held by a holder that publishes nothing, and the tail's timer, delivered while it holds
    // the lock, revokes the claim after it.
    [Fact]
    public async Task A_claim_that_expires_while_a_holder_of_the_lock_publishes_nothing_is_revoked_by_the_tails_timer_after_it()
    {
        await using var nodes = await LateAndIdle.OpenAsync();
        var tail = nodes.Master.Parts!.Delivery;

        Task<int> expiring;
        using (HeldWrites.Start(tail.Writes))
        {
            await nodes.ExpectHeartbeatWhileHeldAsync();
            expiring = Task.Run(nodes.Delivery.DeliverDueTimers);

            // The tail's timer is the only one armed on the clock of delivery. Taken after the holder, it could find a
            // child's acknowledgement first in the lock, which revokes the expired claim itself and disarms the timer.
            await Eventually.HoldsAsync(() => nodes.Delivery.ArmedTimers == 0 || expiring.IsCompleted,
                "The delivery did not run while the lock was held.");
        }

        Assert.True(await expiring.WaitAsync(Bound) >= 1, "The tail's timer was not due.");
        await nodes.ExpectLateRevokedAsync();
        var write = await nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.AtAsync(nodes.Idle, write.Position);
        Assert.Equal(2, Pieces(nodes.Idle));
        await nodes.ExpectLateEndedWithoutHarmAsync();
    }

    // Four intervals of the idle children, each child's clock of silence moving with the master's, so that a child
    // that missed a heartbeat would reach its silence timeout within them. In each the senders wake once, and every
    // child receives one Heartbeat and begins its next wait for a frame; its silence is never due.
    private static async Task ExpectHeartbeatsWhileHeldAsync(ControlledTime sending, IReadOnlyList<IdleLink> links)
    {
        for (var period = 1; period <= 4; period++)
        {
            await Eventually.HoldsAsync(() => sending.ArmedTimers == links.Count, "The connections did not wait idle while the write was held.");
            var arms = links.Select(link => link.Receiving.ArmCount).ToArray();
            var beats = links.Select(link => link.Received(FrameKindEnum.Heartbeat)).ToArray();
            sending.Advance(Interval);
            foreach (var link in links)
            {
                link.Receiving.Advance(Interval);
                Assert.Equal(0, link.Receiving.DeliverDueTimers());
            }

            // The senders run inside DeliverDueTimers: one that waits for the lock must not block the test thread.
            var waking = Task.Run(sending.DeliverDueTimers);

            for (var index = 0; index < links.Count; index++)
            {
                await AwaitReceiveAsync(links[index].Receiving, arms[index]);
                Assert.Equal(beats[index] + 1, links[index].Received(FrameKindEnum.Heartbeat));
            }

            Assert.Equal(links.Count, await waking.WaitAsync(Bound));
        }
    }

    private static int Pieces(EngineDatabase node)
    {
        var pieces = node.Set<PieceSchema.Piece>();
        var count = 0;
        for (var key = 1L; key <= 4; key++)
        {
            count += pieces.Get(key) is null ? 0 : 1;
        }

        return count;
    }

    // A master whose senders and tail run on clocks of the test, a late child that holds back the application of the
    // change of piece 2, and an idle child behind a relay that loaded after it.
    private sealed class LateAndIdle : IAsyncDisposable
    {
        private IDisposable? _suspension;

        private LateAndIdle(EngineDatabase master)
        {
            Master = master;
        }

        public ControlledTime Sending { get; private init; } = null!;

        public ControlledTime Delivery { get; private init; } = null!;

        public EngineDatabase Master { get; private set; } = null!;

        // Behind a link the late child stays without its master.
        public LoopbackLink Link { get; private init; } = null!;

        public EngineDatabase Late { get; private set; } = null!;

        public EngineDatabase Idle { get; private set; } = null!;

        public FrameRelay Relay { get; private set; } = null!;

        public LatticeWriteResult LateWrite { get; private set; }

        public static async Task<LateAndIdle> OpenAsync()
        {
            var sending = new ControlledTime();
            var delivery = new ControlledTime();
            var master = await DeliveryMaster.OpenAsync(timeout: SlowPeerTimeout, inputs: new EngineTestInputs
            {
                SilenceTime = sending,
                DeliveryTime = delivery,
            });
            var nodes = new LateAndIdle(master)
            {
                Sending = sending,
                Delivery = delivery,
                Link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync),
            };
            try
            {
                nodes.Late = await ReplicationNodes.OpenChildAsync(nodes.Link.Address, new EngineTestInputs { Time = new StillTime() });
                nodes._suspension = nodes.Late.SuspendApplying();
                await Eventually.HoldsAsync(() => sending.ArmedTimers == 1, "The late child's connection never went idle.");
                var arms = sending.ArmCount;
                nodes.LateWrite = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));

                // A woken sender's old timer stays armed until its wake has run: only its next wait shows that its send
                // of piece 2, whose deadline runs on the clock of delivery, is not in flight when a step moves that clock.
                await Eventually.HoldsAsync(() => sending.ArmCount > arms && sending.ArmedTimers == 1,
                    "The late child's connection did not wait idle again after sending piece 2.");
                nodes.Relay = FrameRelay.Start(master.ListenUri!);
                nodes.Idle = await ReplicationNodes.OpenChildAsync(nodes.Relay.Address, new EngineTestInputs { Time = new StillTime() });
                await Eventually.HoldsAsync(() => sending.ArmedTimers == 2, "The connections never went idle.");
                await Acknowledged.FirstAsync(master);
                return nodes;
            }
            catch
            {
                await nodes.DisposeAsync();
                throw;
            }
        }

        // While the lock is held: the late claim passes its deadline on the clock of delivery, and an interval later
        // the idle child receives a Heartbeat; the senders have both sent before the test goes on.
        public async Task ExpectHeartbeatWhileHeldAsync()
        {
            var sent = Relay.FromMaster.Count;
            await Eventually.HoldsAsync(() => Sending.ArmedTimers == 2, "The connections did not wait idle while the lock was held.");
            Delivery.Advance(SlowPeerTimeout);
            Sending.Advance(DefaultInterval);

            await Task.Run(Sending.DeliverDueTimers).WaitAsync(Bound);

            await Eventually.HoldsAsync(() => Relay.FromMaster.Count > sent, "The master sent its idle child nothing while the lock was held.");
            Assert.Equal(FrameKindEnum.Heartbeat, Relay.FromMaster[sent].Kind);
            await Eventually.HoldsAsync(() => Sending.ArmedTimers == 2, "The senders did not wait idle again after their heartbeats.");
        }

        public async Task ExpectLateRevokedAsync()
        {
            var tail = Master.Parts!.Delivery;
            await Eventually.HoldsAsync(() =>
            {
                lock (tail.Writes)
                {
                    return tail.CursorCount == 1;
                }
            }, "The expired claim of the late child was not revoked once the lock was free.");
            Assert.Equal(LatticeConnectionStateEnum.Connected, Idle.GetLocalStatus().Connection);
        }

        // Let go, the late child finds its link ended; it holds what it applied, never past the master's position.
        public async Task ExpectLateEndedWithoutHarmAsync()
        {
            _suspension?.Dispose();
            _suspension = null;
            await Late.FollowingTask!.WaitAsync(Bound);
            var status = Late.GetLocalStatus();
            Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
            Assert.Equal(LatticeConnectionStateEnum.Disconnected, status.Connection);
            Assert.True(Late.Position.Sequence <= Master.Position.Sequence);
            Assert.Equal(Late.Position.Sequence >= LateWrite.Position.Sequence, Late.Set<PieceSchema.Piece>().Get(2L) is not null);
            Assert.Null(Late.Set<PieceSchema.Piece>().Get(1L));
        }

        public async ValueTask DisposeAsync()
        {
            _suspension?.Dispose();
            if (Idle is not null)
            {
                await Idle.DisposeAsync();
            }

            if (Relay is not null)
            {
                await Relay.DisposeAsync();
            }

            if (Late is not null)
            {
                await Late.DisposeAsync();
            }

            await Link.DisposeAsync();

            await Master.DisposeAsync();
        }
    }
}
