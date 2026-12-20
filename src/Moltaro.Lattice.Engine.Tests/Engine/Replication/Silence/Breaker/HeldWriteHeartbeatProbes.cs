using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// An idle child receives its heartbeat within its interval whatever a write on the master holds
// (docs/design/milestone-1-engine-contract.md, "Heartbeats"): no send to a child waits for the lock of the writes.
// The write that holds it revokes an expired claim at its publication, or the tail's timer after it; nothing is lost
// or applied twice. The first probes run on the system clock, with a child that allows a silence of 600 ms, and hold
// the write for four such silences.
public sealed class HeldWriteHeartbeatProbes
{
    private static readonly TimeSpan Silence = TimeSpan.FromMilliseconds(600);

    private static readonly TimeSpan HoldFor = 4 * Silence;

    private static readonly TimeSpan SlowPeerTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Idle_children_stay_connected_and_receive_heartbeats_while_a_write_is_held_for_four_silences_across_a_generation_boundary(int children)
    {
        var operation = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { OperationTime = operation });
        var first = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var links = new List<(FrameRelay Relay, EngineDatabase Child)>();
        try
        {
            for (var index = 0; index < children; index++)
            {
                var relay = FrameRelay.Start(master.ListenUri!);
                links.Add((relay, await ReplicationNodes.OpenChildAsync(Quiet(relay.Address), new EngineTestInputs())));
            }

            await Eventually.HoldsAsync(() => links.All(link => Count(link.Relay, FrameKindEnum.Heartbeat) > 0), "The children never went idle.");
            var beats = links.Select(link => Count(link.Relay, FrameKindEnum.Heartbeat)).ToArray();

            using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
            var writing = OwnThread.Run(() => OwnThread.Wait(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8))));
            await held.ReachedAsync();
            operation.Advance(WriteCoordinator.GenerationDuration);

            // The silence of the children passes in real time: the subject of the probe.
            await Task.Delay(HoldFor);

            for (var index = 0; index < links.Count; index++)
            {
                var (relay, child) = links[index];
                Assert.False(child.FollowingTask!.IsCompleted, $"Child {index} ended its link while the write was held: {child.GetLocalStatus().Reason}.");
                Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
                Assert.True(Count(relay, FrameKindEnum.Heartbeat) - beats[index] >= 4,
                    $"Child {index} received {Count(relay, FrameKindEnum.Heartbeat) - beats[index]} heartbeats in four silences while the write was held.");
            }

            Assert.False(held.HasContinued, "The write went on before the test let it.");
            held.Release();
            var write = await writing.WaitAsync(Bound);

            var next = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8));
            Assert.True(next.OperationId.Generation > first.OperationId.Generation, "The generation did not advance once the write was let go.");
            foreach (var (relay, child) in links)
            {
                await Eventually.AtAsync(child, next.Position);
                Assert.Equal(master.Position, child.Position);
                Assert.Equal(3, Pieces(child));
                Assert.Equal(LatticeConnectionStateEnum.Connected, child.GetLocalStatus().Connection);
                Assert.True(Count(relay, FrameKindEnum.Generation) > 0, "The child never received the generation advanced after the held write.");
            }

            Assert.True(write.Position.Sequence < next.Position.Sequence);
        }
        finally
        {
            foreach (var (relay, child) in links)
            {
                await child.DisposeAsync();
                await relay.DisposeAsync();
            }
        }
    }

    // The child's load holds at its first Blocks frame while the write takes the lock and the generation is due; then
    // its capture ends under the lock, after the write.
    [Fact]
    public async Task A_child_whose_load_ends_while_a_write_is_held_across_a_generation_boundary_loads_the_write_once_and_takes_the_new_generation_while_an_idle_child_stays_connected()
    {
        var operation = new ControlledTime();
        var holdLoad = 0;
        var loadHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letLoadGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            OperationTime = operation,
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
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var idle = await ReplicationNodes.OpenChildAsync(Quiet(relay.Address), new EngineTestInputs());
        await Eventually.HoldsAsync(() => Count(relay, FrameKindEnum.Heartbeat) > 0, "The idle child never went idle.");

        Volatile.Write(ref holdLoad, 1);
        var loading = ReplicationNodes.OpenChildAsync(master.ListenUri!);
        EngineDatabase? loaded = null;
        try
        {
            await loadHeld.Task.WaitAsync(Bound);
            using var held = HeldPublication.Arm(master, PublicationPointEnum.BeforePosition);
            var writing = OwnThread.Run(() => OwnThread.Wait(master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8))));
            await held.ReachedAsync();
            operation.Advance(WriteCoordinator.GenerationDuration);
            letLoadGo.TrySetResult();
            var beats = Count(relay, FrameKindEnum.Heartbeat);

            await Task.Delay(HoldFor);

            Assert.False(idle.FollowingTask!.IsCompleted, $"The idle child ended its link while the write was held: {idle.GetLocalStatus().Reason}.");
            Assert.True(Count(relay, FrameKindEnum.Heartbeat) - beats >= 4, "The idle child received too few heartbeats while the write was held.");
            Assert.False(held.HasContinued, "The write went on before the test let it.");
            held.Release();
            var write = await writing.WaitAsync(Bound);
            loaded = await loading.WaitAsync(Bound);

            await Eventually.AtAsync(loaded, write.Position);
            await Eventually.AtAsync(idle, write.Position);
            Assert.Equal(2, Pieces(loaded));
            Assert.Equal(2, Pieces(idle));
            var forwarded = await loaded.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(3, 8)).AsTask().WaitAsync(Bound);
            Assert.True(forwarded.OperationId.Generation > first.OperationId.Generation,
                "The child that loaded across the generation boundary forwards its write in the generation before it.");
            await Eventually.AtAsync(idle, forwarded.Position);
            Assert.Equal(LatticeConnectionStateEnum.Connected, idle.GetLocalStatus().Connection);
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

        var holder = new LockHolder(tail.Writes);
        Task<int> expiring;
        try
        {
            await nodes.ExpectHeartbeatWhileHeldAsync();
            expiring = Task.Run(nodes.Delivery.DeliverDueTimers);
        }
        finally
        {
            await holder.ReleaseAsync(() => { });
        }

        Assert.True(await expiring.WaitAsync(Bound) >= 1, "The tail's timer was not due.");
        await nodes.ExpectLateRevokedAsync();
        var write = await nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await Eventually.AtAsync(nodes.Idle, write.Position);
        Assert.Equal(2, Pieces(nodes.Idle));
        await nodes.ExpectLateEndedWithoutHarmAsync();
    }

    // A child that allows a silence of Silence.
    private static LatticeDatabaseOptions Quiet(Uri masterUri) => new()
    {
        DatabaseName = TestOptions.DatabaseName,
        Role = LatticeRoleEnum.Child,
        PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        MasterUri = masterUri,
        SynchronizationTimeout = Bound,
        MasterSilenceTimeout = Silence,
    };

    private static int Count(FrameRelay relay, FrameKindEnum kind) => relay.ToChild.Count(frame => frame.Kind == kind);

    private static int Pieces(EngineDatabase node)
    {
        var pieces = node.Set<PieceSchema.Piece>();
        var count = 0;
        for (var key = 1L; key <= 3; key++)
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
                OperationTime = new ControlledTime(),
            });
            var nodes = new LateAndIdle(master) { Sending = sending, Delivery = delivery };
            try
            {
                nodes.Late = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs { SilenceTime = new ControlledTime() });
                nodes._suspension = nodes.Late.SuspendApplying();
                nodes.LateWrite = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
                nodes.Relay = FrameRelay.Start(master.ListenUri!);
                nodes.Idle = await ReplicationNodes.OpenChildAsync(nodes.Relay.Address, new EngineTestInputs { SilenceTime = new ControlledTime() });
                await Eventually.HoldsAsync(() => sending.ArmedTimers == 2, "The connections never went idle.");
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
            Sending.Advance(DefaultTimeout / 3);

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

            await Master.DisposeAsync();
        }
    }
}
