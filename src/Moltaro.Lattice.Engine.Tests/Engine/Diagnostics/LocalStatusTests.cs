using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Diagnostics.StatusChecks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Diagnostics;

[Collection<ForcedGarbageCollectionCollection>]
public sealed class LocalStatusTests
{
    [Fact]
    public void The_observation_has_no_public_constructor_or_writable_properties_and_only_exposes_values()
    {
        var type = typeof(LatticeDatabaseStatus);
        Assert.True(type.IsSealed);
        Assert.Empty(type.GetConstructors());
        Assert.All(type.GetProperties(), property =>
        {
            Assert.Null(property.SetMethod);
            Assert.True(property.PropertyType.IsValueType);
        });
    }

    [Fact]
    public async Task The_master_distinguishes_unavailable_measurements_from_zero_and_each_observation_stands_alone()
    {
        await using var master = EngineDatabase.Create(ReplicationNodes.MasterOptions(PieceSchema.Schema, LoopbackAddresses.NextListenUri()),
            new EngineTestInputs { DisableBackgroundMaintenance = true });
        Inactive(master, LatticeRoleEnum.Master, LatticeDatabaseStateEnum.Created);
        await master.OpenAsync().AsTask().WaitAsync(Bound);
        var position = master.Position;
        var start = DateTimeOffset.UtcNow;
        var ready = master.GetLocalStatus();
        Assert.InRange(ready.ObservedAtUtc, start, DateTimeOffset.UtcNow);
        Assert.Equal(TimeSpan.Zero, ready.ObservedAtUtc.Offset);
        Assert.Equal(LatticeRoleEnum.Master, ready.Role);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, ready.State);
        Assert.Equal(LatticeConnectionStateEnum.NotApplicable, ready.Connection);
        Assert.Equal(LatticeStatusReasonEnum.None, ready.Reason);
        Assert.Equal(LatticeMaintenanceFailureEnum.None, ready.MaintenanceFailure);
        Assert.Equal(0L, ready.PendingDeliveryBytes);
        Assert.Equal(0, ready.QueuedWrites);
        Budget(master.Budget, ready);
        Allocation(master, 0);

        var published = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var later = master.GetLocalStatus();
        Assert.NotSame(ready, later);
        Assert.Equal(published.Position, later.Position);
        Assert.NotEqual(position, published.Position);
        Budget(master.Budget, later);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        Inactive(master, LatticeRoleEnum.Master, LatticeDatabaseStateEnum.Closed);
        Assert.Equal(position, ready.Position);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, ready.State);
    }

    [Fact]
    public async Task The_master_can_be_inspected_during_open_before_it_becomes_ready()
    {
        using var beforeReady = new HeldEngineCallback();
        await using var master = EngineDatabase.Create(ReplicationNodes.MasterOptions(PieceSchema.Schema, LoopbackAddresses.NextListenUri()),
            new EngineTestInputs { BeforeMasterReady = beforeReady.Hold });
        var opening = OwnThread.Run(() => master.OpenAsync().AsTask());
        using (beforeReady)
        {
            await beforeReady.ReachedAsync(opening);
            var loading = master.GetLocalStatus();
            Assert.Equal(LatticeDatabaseStateEnum.Loading, loading.State);
            Assert.Equal(LatticeConnectionStateEnum.NotApplicable, loading.Connection);
            NoProgress(loading);
            Budget(master.Budget, loading);
            Assert.False(beforeReady.HasContinued);
        }

        await opening.WaitAsync(Bound);
    }

    [Fact]
    public async Task The_child_can_be_inspected_through_handshake_load_and_real_catch_up_while_a_writer_holds_the_lock()
    {
        using var handshake = new HeldMasterSend(FrameKindEnum.HelloReply);
        using var load = new HeldMasterSend(FrameKindEnum.LoadEnd);
        using var placement = new HeldEngineCallback();
        using var preparation = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs
        {
            BeforeMasterSend = async (bytes, token) =>
            {
                await handshake.WaitAsync(bytes, token);
                await load.WaitAsync(bytes, token);
            },
        });
        await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8));
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound),
            new EngineTestInputs
            {
                BeforeReceivedRootListGrowth = (_, _, _, _) => placement.Hold(),
                BeforeChildPreparationMember = _ => preparation.Hold(),
            });
        Inactive(child, LatticeRoleEnum.Child, LatticeDatabaseStateEnum.Created);
        using (handshake)
        using (load)
        using (placement)
        using (preparation)
        {
            var opening = child.OpenAsync().AsTask();
            await handshake.EnteredAsync();
            Opening(LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting);

            // The capture already includes the first root. This insert must arrive during catch-up.
            await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
            handshake.Dispose();
            await load.EnteredAsync();
            await Eventually.HoldsAsync(() => child.State == LatticeDatabaseStateEnum.Loading, "The handshake did not finish.");
            // Holding LoadEnd still lets the child build and charge its storage.
            // Hold local placement too so the budget stays fixed across both reads.
            await placement.ReachedAsync(opening);
            Opening(LatticeDatabaseStateEnum.Loading, LatticeConnectionStateEnum.Connected);
            Assert.False(placement.HasContinued);
            placement.Release();
            load.Dispose();
            await preparation.ReachedAsync(opening);
            Opening(LatticeDatabaseStateEnum.CatchingUp, LatticeConnectionStateEnum.Connected);
            Assert.False(preparation.HasContinued);
            preparation.Release();
            await opening.WaitAsync(Bound);
        }

        var ready = child.GetLocalStatus();
        Assert.Equal(LatticeDatabaseStateEnum.Ready, ready.State);
        Assert.Equal(LatticeConnectionStateEnum.Connected, ready.Connection);
        Assert.Equal(LatticeStatusReasonEnum.None, ready.Reason);
        Assert.Equal(master.Position, ready.Position);
        Assert.Null(ready.PendingDeliveryBytes);
        Assert.Equal(0, ready.QueuedWrites);
        await master.CloseAsync().AsTask().WaitAsync(Bound);
        await child.FollowingTask!.WaitAsync(Bound);
        var lost = child.GetLocalStatus();
        Assert.Equal(LatticeDatabaseStateEnum.Ready, lost.State);
        Assert.Equal(LatticeConnectionStateEnum.Disconnected, lost.Connection);
        Assert.Equal(LatticeStatusReasonEnum.MasterClosed, lost.Reason);
        Assert.Equal(ready.Position, lost.Position);
        Assert.Equal(0, lost.QueuedWrites);
        Assert.Null(lost.PendingDeliveryBytes);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
        await child.CloseAsync().AsTask().WaitAsync(Bound);
        Inactive(child, LatticeRoleEnum.Child, LatticeDatabaseStateEnum.Closed);

        void Opening(LatticeDatabaseStateEnum state, LatticeConnectionStateEnum connection)
        {
            var status = child.GetLocalStatus();
            Assert.Equal(LatticeRoleEnum.Child, status.Role);
            Assert.Equal(state, status.State);
            Assert.Equal(connection, status.Connection);
            Assert.Equal(LatticeStatusReasonEnum.None, status.Reason);
            NoProgress(status);
            Budget(child.Budget, status);
        }
    }

    [Fact]
    public async Task Continuous_observation_sees_compatible_states_during_publication_and_close()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(Bound);
        var polling = OwnThread.Run(() =>
        {
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested();
                var status = child.GetLocalStatus();
                if (status.State == LatticeDatabaseStateEnum.Closed)
                {
                    Assert.Equal(LatticeConnectionStateEnum.Inactive, status.Connection);
                    Assert.Equal(LatticeStatusReasonEnum.None, status.Reason);
                    NoProgress(status);
                    Assert.Null(status.MemoryLimitBytes);
                    Assert.Null(status.MemoryUsedBytes);
                    return;
                }

                Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
                Assert.Equal(LatticeConnectionStateEnum.Connected, status.Connection);
                Assert.Equal(LatticeStatusReasonEnum.None, status.Reason);
                Assert.NotNull(status.Position);
                Assert.Equal(0, status.QueuedWrites);
                Assert.Null(status.PendingDeliveryBytes);
                started.TrySetResult();
                Thread.Yield();
            }
        });
        try
        {
            await started.Task.WaitAsync(Bound);
            var pieces = master.Set<PieceSchema.Piece>();
            for (var key = 1; key <= 64; key++)
            {
                await pieces.InsertAsync(PieceSchema.Of(key, 8));
            }

            await child.WaitForPositionAsync(master.Position, Bound);
            await child.CloseAsync().AsTask().WaitAsync(Bound);
            await polling.WaitAsync(Bound);
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    [Fact]
    public void A_retained_observation_does_not_hold_the_database_or_its_inputs_alive()
    {
        var (status, database, input) = Observe();
        GC.Collect();
        Assert.False(database.IsAlive);
        Assert.False(input.IsAlive);
        GC.KeepAlive(status);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (LatticeDatabaseStatus Status, WeakReference Database, WeakReference Input) Observe()
    {
        var options = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
        };
        using var database = EngineDatabase.Create(options, new EngineTestInputs { DisableBackgroundMaintenance = true });
        database.OpenAsync().GetAwaiter().GetResult();
        return (database.GetLocalStatus(), new WeakReference(database), new WeakReference(options));
    }
}
