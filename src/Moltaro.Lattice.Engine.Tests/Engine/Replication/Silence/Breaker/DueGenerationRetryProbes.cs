using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.MasterSilence;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Silence.Breaker;

// An idle child of a MemoryOnly master holds a generation the master admits, and its fresh writes are not refused as
// expired, also when a holder of the lock of the writes keeps the sender from advancing a due generation: the sender
// tries again once a second, no sooner, and a heartbeat never waits for the lock (docs/design/operation-retry-protocol.md,
// "Expiry, cleanup and crash ordering"). A durable master's sender keeps its idle wait, and the rotation of the store wakes
// it. The first generation starts when the master opens, S; it is due at S + 60 s and closes at S + 120 s. Every clock
// belongs to the test.
public sealed class DueGenerationRetryProbes
{
    // ChildConnection.DueGenerationRetry.
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Generation = WriteCoordinator.GenerationDuration;

    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    // A heartbeat every two minutes: an idle sender wakes once a generation duration after its load, at S + 60 s.
    private static readonly TimeSpan RareHeartbeats = TimeSpan.FromMinutes(6);

    // The holder keeps the lock from before the due time; with 58 held wakes it lets go a second before the close.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 1)]
    [InlineData(3, 58)]
    public async Task Idle_children_take_the_next_generation_at_the_first_retry_after_a_holder_that_publishes_nothing_lets_the_lock_go_and_their_fresh_writes_are_admitted_once_the_first_generation_closes(int children, int heldWakes)
    {
        await using var nodes = await IdleNodes.OpenAsync(durable: false, children, RareHeartbeats);

        using (HeldWrites.Start(nodes.Writes))
        {
            await nodes.StepAsync(Generation, wakes: children);
            for (var wake = 0; wake < heldWakes; wake++)
            {
                await nodes.StepAsync(Retry - Millisecond, wakes: 0);
                await nodes.StepAsync(Millisecond, wakes: children);
            }
        }

        await nodes.ExpectAdvancedAsync();
        await nodes.StepAsync(Retry, wakes: children);
        await nodes.ExpectEachReceivedAsync(FrameKindEnum.Generation, 1);
        await nodes.StepAsync(Retry, wakes: 0);
        await nodes.StepAsync(2 * Generation - nodes.Elapsed, wakes: 0);

        await nodes.ExpectFreshWritesAdmittedAsync();
    }

    // A heartbeat every ten seconds: the holder keeps the lock from before the due time across the next heartbeat.
    [Fact]
    public async Task While_a_holder_keeps_the_lock_past_the_due_time_its_senders_wake_once_a_second_and_their_idle_children_receive_every_heartbeat_and_never_reach_their_silence()
    {
        var interval = TimeSpan.FromSeconds(10);
        await using var nodes = await IdleNodes.OpenAsync(durable: false, children: 2, 3 * interval);
        for (var beat = 1; beat <= 5; beat++)
        {
            await nodes.StepAsync(interval, wakes: 2);
            await nodes.ExpectEachReceivedAsync(FrameKindEnum.Heartbeat, beat);
        }

        using (HeldWrites.Start(nodes.Writes))
        {
            await nodes.StepAsync(interval, wakes: 2);
            await nodes.ExpectEachReceivedAsync(FrameKindEnum.Heartbeat, 6);
            for (var wake = 1; wake <= 12; wake++)
            {
                await nodes.StepAsync(Retry - Millisecond, wakes: 0);
                await nodes.StepAsync(Millisecond, wakes: 2);
                if (wake == 10)
                {
                    await nodes.ExpectEachReceivedAsync(FrameKindEnum.Heartbeat, 7);
                }
            }
        }

        await nodes.ExpectAdvancedAsync();
        await nodes.StepAsync(Retry, wakes: 2);
        await nodes.ExpectEachReceivedAsync(FrameKindEnum.Generation, 1);

        // The Generation frame follows every heartbeat sent before it.
        Assert.All(nodes.Links, link => Assert.Equal(7, link.Received(FrameKindEnum.Heartbeat)));
        await nodes.ExpectFreshWritesAdmittedAsync();
    }

    // Three senders wake at the due time while a holder keeps the lock. The first of them to read its clock of the
    // silence, which it does after reading the generation it gives and before deciding how long to wait, lets the holder
    // go and advances the generation as a maintenance turn does (HeldGenerationTests). A sender may have given the old
    // generation or the new one; either way its child holds the new one a second later, not a generation later.
    [Fact]
    public async Task Each_idle_child_holds_the_next_generation_a_second_after_the_due_time_when_it_advances_between_one_senders_reading_of_the_generation_and_its_wait()
    {
        await using var nodes = await IdleNodes.OpenAsync(durable: false, children: 3, RareHeartbeats);
        var next = nodes.First.OperationId.Generation + 1;
        HeldWrites? held = HeldWrites.Start(nodes.Writes);
        try
        {
            nodes.Sending.OnNextTimestamp(() =>
            {
                Interlocked.Exchange(ref held, null)?.Dispose();
                lock (nodes.Writes)
                {
                    nodes.Master.Parts!.Coordinator.MaintainReceipts();
                }
            });

            await nodes.StepAsync(Generation, wakes: 3);
            Assert.Null(held);
        }
        finally
        {
            Interlocked.Exchange(ref held, null)?.Dispose();
        }

        Assert.True(await nodes.StepAsync(Retry, wakes: null) > 0, "No sender tried again a second after the due time.");
        foreach (var link in nodes.Links)
        {
            await Eventually.HoldsAsync(() => link.Child.Forwarder!.Generation == next,
                "A child did not hold the next generation a second after the due time.");
            Assert.Equal(1, link.Received(FrameKindEnum.Generation));
        }
    }

    // A heartbeat every three minutes. The sender's idle wake falls a tick before the due time, so its next falls a tick
    // before the close, and until then its child holds the first generation. A fresh write that the child forwards just
    // before that wake waits for the lock behind a write while the first generation closes.
    [Fact]
    public async Task A_fresh_write_that_an_idle_child_forwards_just_before_the_close_is_admitted_also_when_its_senders_idle_wake_fell_just_before_the_due_time()
    {
        await using var nodes = await IdleNodes.OpenAsync(durable: false, children: 1, TimeSpan.FromMinutes(9));
        nodes.Sending.Advance(Tick);
        await nodes.StepAsync(Generation - Tick, wakes: 1);
        await nodes.StepAsync(Generation - Tick, wakes: 0);
        Assert.Equal(0, nodes.Links[0].Received(FrameKindEnum.Generation));

        Task<LatticeWriteResult> forwarding;
        using (HeldWrites.Start(nodes.Writes))
        {
            forwarding = nodes.Links[0].Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 4)).AsTask();
            nodes.Operation.Advance(2 * Tick);
        }

        var forwarded = await forwarding.WaitAsync(Bound);

        Assert.True(forwarded.Changed);
    }

    // The store rotates the generation on its own clock, which the test delivers only once the holder lets go. The clock of
    // the senders stands still from then on: the rotation alone wakes the sender.
    [Fact]
    public async Task A_durable_masters_sender_keeps_its_idle_wait_while_a_holder_keeps_the_lock_past_the_due_time_and_gives_its_child_the_next_generation_once_as_soon_as_the_store_has_rotated_it()
    {
        await using var nodes = await IdleNodes.OpenAsync(durable: true, children: 1, RareHeartbeats);

        using (HeldWrites.Start(nodes.Writes))
        {
            await nodes.StepAsync(Generation, wakes: 1);
            await nodes.StepAsync(Retry, wakes: 0);
        }

        Assert.True(await Task.Run(nodes.Operation.DeliverDueTimers).WaitAsync(Bound) > 0, "The store's rotation was not due.");
        await Eventually.HoldsAsync(() => nodes.Master.Parts!.Coordinator.AdvertisedGeneration > nodes.First.OperationId.Generation,
            "The store did not rotate the generation.");
        await nodes.ExpectEachReceivedAsync(FrameKindEnum.Generation, 1);
        await nodes.ExpectFreshWritesAdmittedAsync();

        // The change of that write follows every Generation frame sent before it.
        await nodes.ExpectEachReceivedAsync(FrameKindEnum.Transaction, 1);
        await nodes.ExpectEachReceivedAsync(FrameKindEnum.Generation, 1);
    }

    // A master with piece 1 written at S and idle children behind relays. Its clocks of the operations and of the
    // senders, and each child's clock of the silence, move together by StepAsync; its clock of delivery stands still, as
    // no claim is the subject here. A durable master runs without background maintenance, as its store rotates.
    private sealed class IdleNodes : IAsyncDisposable
    {
        private readonly List<IdleLink> _links = [];

        private int[] _receiveArms = [];

        private IdleNodes(EngineDatabase master, ControlledTime operation, ControlledTime sending)
        {
            Master = master;
            Operation = operation;
            Sending = sending;
        }

        public EngineDatabase Master { get; }

        public ControlledTime Operation { get; }

        public ControlledTime Sending { get; }

        public IReadOnlyList<IdleLink> Links => _links;

        public LatticeWriteResult First { get; private set; }

        // How far the clock of the operations has moved since S.
        public TimeSpan Elapsed { get; private set; }

        public Lock Writes => Master.Parts!.Delivery.Writes;

        public static async Task<IdleNodes> OpenAsync(bool durable, int children, TimeSpan silenceTimeout)
        {
            var operation = new ControlledTime();
            var sending = new ControlledTime();
            var options = durable
                ? new LatticeDatabaseOptions
                {
                    DatabaseName = TestOptions.DatabaseName,
                    PersistenceProvider = new ControlledProvider(),
                    Schema = PieceSchema.Schema,
                    ListenUri = LoopbackAddresses.NextListenUri(),
                    OpenTimeout = Bound,
                }
                : ReplicationNodes.MasterOptions(PieceSchema.Schema, LoopbackAddresses.NextListenUri());
            var nodes = new IdleNodes(EngineDatabase.Create(options, new EngineTestInputs
            {
                // Apart, although they move together: a probe counts the waits of the senders.
                OperationTime = operation,
                SilenceTime = sending,
                DisableBackgroundMaintenance = durable,
            }), operation, sending);
            try
            {
                await ListenFailure.ExplainAsync(nodes.Master.OpenAsync().AsTask().WaitAsync(Bound));
                nodes.First = await nodes.Master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 4)).AsTask().WaitAsync(Bound);
                for (var index = 0; index < children; index++)
                {
                    nodes._links.Add(await IdleLink.OpenAsync(nodes.Master, silenceTimeout));
                }

                await Eventually.HoldsAsync(() => sending.ArmedTimers == children, "The connections never went idle.");
                return nodes;
            }
            catch
            {
                await nodes.DisposeAsync();
                throw;
            }
        }

        // Moves the clocks by the time given: no child's silence falls due, and exactly the senders given wake, or any
        // number when none is given, each of which then waits idle again once. Returns how many woke.
        public async Task<int> StepAsync(TimeSpan elapsed, int? wakes)
        {
            _receiveArms = [.. _links.Select(link => link.Receiving.ArmCount)];
            var arms = Sending.ArmCount;
            Operation.Advance(elapsed);
            Sending.Advance(elapsed);
            Elapsed += elapsed;
            foreach (var link in _links)
            {
                link.Receiving.Advance(elapsed);
                Assert.Equal(0, link.Receiving.DeliverDueTimers());
            }

            // The senders run inside DeliverDueTimers: one that waits for the lock must not block the test thread.
            var woke = await Task.Run(Sending.DeliverDueTimers).WaitAsync(Bound);
            if (wakes is { } expected)
            {
                Assert.Equal(expected, woke);
            }

            await Eventually.HoldsAsync(() => Sending.ArmCount == arms + woke && Sending.ArmedTimers == _links.Count,
                $"The senders that woke at {Elapsed} did not each wait idle again once.");
            return woke;
        }

        // For a MemoryOnly master whose holder has let go: its maintenance has advanced the generation. Another holder,
        // such as the master's acknowledgement of a child's first Applied, can still keep a sender's wake from advancing
        // it, and that sender tries again a second later; the next step's one wake needs the generation advanced.
        public Task ExpectAdvancedAsync() => Eventually.HoldsAsync(
            () => Master.Parts!.Coordinator.HasAdvertised(First.OperationId.Generation + 1),
            "The master did not advance the generation once the holder let go.");

        // Every child has received exactly the frames of the kind given, and has read them: it waits for its next frame.
        public async Task ExpectEachReceivedAsync(FrameKindEnum kind, int count)
        {
            for (var index = 0; index < _links.Count; index++)
            {
                var link = _links[index];
                await Eventually.HoldsAsync(() => link.Received(kind) == count,
                    $"Child {index} received {link.Received(kind)} frames {kind} by {Elapsed}, not {count}.");
                await AwaitReceiveAsync(link.Receiving, _receiveArms[index]);
            }
        }

        // Each child forwards a fresh write of its own key, minted in the generation it holds; the master admits it.
        public async Task ExpectFreshWritesAdmittedAsync()
        {
            for (var index = 0; index < _links.Count; index++)
            {
                var pieces = _links[index].Child.Set<PieceSchema.Piece>();
                var forwarded = await pieces.InsertAsync(PieceSchema.Of(index + 2, 4)).AsTask().WaitAsync(Bound);

                Assert.True(forwarded.Changed);
                Assert.True(forwarded.OperationId.Generation > First.OperationId.Generation,
                    $"Child {index} forwarded a write in the generation it held before the holder.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var link in _links)
            {
                await link.DisposeAsync();
            }

            await Master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }
}
