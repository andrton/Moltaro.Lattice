using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.ReplicationNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks;

public sealed class LockWriteHandoffTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_reset_on_either_side_of_registration_refuses_or_covers_the_complete_request(bool batch, bool accepted)
    {
        var storage = new HeldPersistence();
        using var cutoff = new HeldEngineCallback();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            Persistence = storage,
            BeforeForwardedRegistration = reset =>
            {
                if (!accepted)
                {
                    reset();
                }
            },
            AfterForwardedRegistration = (registered, reset) =>
            {
                decision.TrySetResult(registered);
                if (accepted)
                {
                    reset();
                }

                cutoff.Hold();
            },
        });

        // Behind a link the owner stays without its master.
        await using var link = new LoopbackLink(master.ListenUri!, LoopbackLink.CopyAsync);
        await using var owner = await OpenChildAsync(link.Address);
        await using var reader = await OpenChildAsync(master.ListenUri!);
        var edit = await owner.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = edit.LockLostToken;
        var before = master.Position;
        try
        {
            var writing = InsertAsync(owner, batch);
            await cutoff.ReachedAsync();
            Assert.Equal(accepted, await decision.Task.WaitAsync(Bound));
            await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
            await DisconnectedAsync(owner);
            Assert.True(lost.IsCancellationRequested);
            Assert.False(cutoff.HasContinued);
            Assert.Equal(before, master.Position);

            if (accepted)
            {
                Assert.Null(await reader.Locks.TryAcquireSharedAsync(Team).AsTask().WaitAsync(Bound));
                var reading = reader.Locks.AcquireSharedAsync(Team).AsTask();
                cutoff.Release();
                await storage.NextAsync();
                Assert.False(reading.IsCompleted);
                Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
                Assert.Equal(before, master.Position);
                storage.ReleaseAll();

                await using var next = await reading.WaitAsync(Bound);
                Assert.Equal(before.Sequence + 1, reader.Position.Sequence);
                Assert.NotNull(reader.Set<PieceSchema.Piece>().Get(1L));
                Assert.Equal(batch, reader.Set<PieceSchema.Piece>().Get(2L) is not null);
                Assert.Single(storage.Commits);
            }
            else
            {
                await using var next = await reader.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
                cutoff.Release();
                await Eventually.HoldsAsync(() => ConnectionProbe.Count(master) == 1, "The old receiver did not exit.");
                Assert.Equal(before, master.Position);
                Assert.Empty(storage.Commits);
                Assert.Null(reader.Set<PieceSchema.Piece>().Get(1L));
            }
        }
        finally
        {
            cutoff.Release();
            storage.ReleaseAll();
            await edit.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_durable_batch_on_a_lost_connection_blocks_handoff_until_publication_or_rollback(bool rollback)
    {
        var provider = new ControlledProvider();
        await using var nodes = await ForwardingNodes.OpenAsync(store: provider, relay: true);
        await using var reader = await OpenChildAsync(nodes.Master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        using var held = new HeldEngineCallback();
        if (rollback)
        {
            provider.Committing = async _ =>
            {
                await held.HoldAsync();
                throw new LatticeException(LatticeErrorEnum.Unavailable, "Definite rollback.");
            };
        }
        else
        {
            provider.Committed = held.Hold;
        }

        var edit = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = edit.LockLostToken;
        var before = nodes.Master.Position;
        var write = InsertAsync(nodes.Child, batch: true);
        await held.ReachedAsync(write);
        nodes.Cut();
        await ErrorAsync(write, LatticeErrorEnum.IndeterminateOutcome);
        await DisconnectedAsync(nodes.Child);
        await Eventually.HoldsAsync(() => ConnectionProbe.Count(nodes.Master) == 1, "The master did not remove the owner.");
        Assert.True(lost.IsCancellationRequested);
        Assert.Equal(!rollback, provider.Receipts.ContainsKey(nodes.LastOperation));
        Assert.Equal(before, nodes.Master.Position);
        Assert.Null(await reader.Locks.TryAcquireSharedAsync(Team).AsTask().WaitAsync(Bound));
        var waiting = await QueueAsync(reader, nodes.Time, shared: true);
        held.Release();
        await using var read = await waiting.WaitAsync(Bound);
        Assert.Equal(rollback ? before.Sequence : before.Sequence + 1, reader.Position.Sequence);
        Assert.Equal(!rollback, reader.Set<PieceSchema.Piece>().Get(1L) is not null);
        Assert.Equal(!rollback, reader.Set<PieceSchema.Piece>().Get(2L) is not null);
        await edit.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Losing_the_write_reply_after_publication_retains_the_effects_for_the_next_child(bool batch)
    {
        await using var master = await OpenMasterAsync(PieceSchema.Schema);
        using var held = new HeldEngineCallback();
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind == Moltaro.Lattice.Replication.FrameKindEnum.WriteReply)
            {
                held.Hold();
            }

            return [frame];
        });
        await using var owner = await OpenChildAsync(relay.Address);
        await using var reader = await OpenChildAsync(master.ListenUri!);
        var edit = await owner.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var writing = InsertAsync(owner, batch);
        try
        {
            await held.ReachedAsync(writing);
            Assert.NotNull(master.Set<PieceSchema.Piece>().Get(1L));
            Assert.Null(await reader.Locks.TryAcquireSharedAsync(Team).AsTask().WaitAsync(Bound));
            relay.Cut();
        }
        finally
        {
            held.Release();
        }

        await ErrorAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
        await using var read = await reader.Locks.AcquireSharedAsync(Team).AsTask().WaitAsync(Bound);
        Assert.Equal(master.Position, reader.Position);
        Assert.NotNull(reader.Set<PieceSchema.Piece>().Get(1L));
        Assert.Equal(batch, reader.Set<PieceSchema.Piece>().Get(2L) is not null);
        await edit.DisposeAsync().AsTask().WaitAsync(Bound);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_retry_that_times_out_on_the_holder_still_covers_the_other_childs_original(bool durable, bool cut)
    {
        var timeout = TimeSpan.FromSeconds(2);
        var storage = new HeldPersistence();
        var provider = new ControlledProvider();
        await using var nodes = await ForwardingNodes.OpenAsync(persistence: durable ? null : storage,
            admissionTimeout: timeout, relay: true, store: durable ? provider : null);
        var id = default(LatticeOperationId);
        await using var origin = await OpenChildAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            MasterUri = nodes.Master.ListenUri,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            OperationSubmitting = value => id = value,
        }, new EngineTestInputs { Time = new StillTime() });
        using var commit = new HeldEngineCallback();
        provider.Committing = _ => commit.HoldAsync();
        var edit = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        try
        {
            var original = InsertAsync(origin, batch: false);
            if (durable)
            {
                await commit.ReachedAsync(original);
            }
            else
            {
                await storage.NextAsync();
            }

            Assert.True(id.IsValid);
            var arms = nodes.Time.ArmCount;
            var repeated = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(
                PieceSchema.Of(1, 8), id).AsTask();
            await nodes.ExpectDeadlineArmedAsync(repeated, arms);
            Advance(nodes.Time, timeout);
            await ErrorAsync(repeated, LatticeErrorEnum.IndeterminateOutcome);
            Assert.Equal(LatticeConnectionStateEnum.Connected, nodes.Child.GetLocalStatus().Connection);
            var release = edit.DisposeAsync().AsTask();
            // The marker crosses the same ordered request queue as release.
            await using var marker = await nodes.Child.Locks.AcquireExclusiveAsync("marker").AsTask().WaitAsync(Bound);
            Assert.False(release.IsCompleted);
            Assert.False(original.IsCompleted);
            if (cut)
            {
                nodes.Cut();
                await DisconnectedAsync(nodes.Child);
                await release.WaitAsync(Bound);
                await Eventually.HoldsAsync(() => ConnectionProbe.Count(nodes.Master) == 1, "The old owner was not removed.");
            }

            Assert.Null(await nodes.Master.Locks.TryAcquireSharedAsync(Team));
            var reading = await QueueAsync(origin, nodes.Time, shared: true);
            commit.Release();
            storage.ReleaseAll();
            await using var granted = await reading.WaitAsync(Bound);
            Assert.NotNull(origin.Set<PieceSchema.Piece>().Get(1L));
            await release.WaitAsync(Bound);
            Assert.Equal((await original.WaitAsync(Bound)).Position, origin.Position);
            Assert.Equal(1UL, nodes.Master.Position.Sequence);
        }
        finally
        {
            commit.Release();
            storage.ReleaseAll();
            await edit.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    [Fact]
    public async Task A_later_write_on_the_live_owner_does_not_extend_the_earlier_release()
    {
        var storage = new HeldPersistence();
        await using var nodes = await ForwardingNodes.OpenAsync(persistence: storage);
        await using var reader = await OpenChildAsync(nodes.Master.ListenUri!, new EngineTestInputs { Time = new StillTime() });
        var edit = await nodes.Child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound);
        var lost = edit.LockLostToken;
        try
        {
            var first = InsertAsync(nodes.Child, batch: false);
            var held = await storage.NextAsync();
            var release = edit.DisposeAsync().AsTask();
            var marker = await nodes.Child.Locks.AcquireSharedAsync("marker").AsTask().WaitAsync(Bound);
            var later = nodes.Child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            var status = await nodes.Child.GetOperationStatusAsync(nodes.LastOperation).AsTask().WaitAsync(Bound);
            Assert.Equal(LatticeOperationStateEnum.Pending, status.State);
            var waiting = await QueueAsync(reader, nodes.Time, shared: true);
            Assert.False(release.IsCompleted);
            held.Release();
            await storage.NextAsync();

            await release.WaitAsync(Bound);
            await using var granted = await waiting.WaitAsync(Bound);
            Assert.Equal((await first.WaitAsync(Bound)).Position, reader.Position);
            Assert.NotNull(reader.Set<PieceSchema.Piece>().Get(1L));
            Assert.Null(reader.Set<PieceSchema.Piece>().Get(2L));
            Assert.False(later.IsCompleted);
            Assert.False(lost.IsCancellationRequested);

            storage.ReleaseAll();
            await later.WaitAsync(Bound);
            await marker.DisposeAsync().AsTask().WaitAsync(Bound);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }

    private static async Task<LatticeWriteResult> InsertAsync(EngineDatabase child, bool batch)
    {
        var first = PieceSchema.Of(1, 8);
        if (!batch)
        {
            return await child.Set<PieceSchema.Piece>().InsertAsync(first).AsTask().WaitAsync(Bound);
        }

        using var changes = child.CreateWriteBatch();
        changes.Insert(first);
        changes.Insert(PieceSchema.Of(2, 8));
        return await changes.CommitAsync().AsTask().WaitAsync(Bound);
    }
}
