using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Capacity;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Diagnostics.StatusChecks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Diagnostics;

public sealed class PressureStatusTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Pressure_during_receipt_or_preparation_clears_on_progress_or_close(bool receive, bool close)
    {
        const long limit = 3L * InstanceBudget.Segment;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var source = master.Set<PieceSchema.Piece>();
        await source.InsertAsync(PieceSchema.Of(1, 8));
        var paused = new TaskCompletionSource<ChildPressureSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        EngineDatabase? receiving = null;
        IDisposable? held = null;
        await using var child = EngineDatabase.Create(ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, limit),
            new EngineTestInputs
            {
                DisableBackgroundMaintenance = true,
                BeforeChildTransactionFrame = receive ? (_, _) => HoldRoom() : null,
                BeforeReceivedRootListGrowth = (count, _, _, _) =>
                {
                    if (!receive && count == 4)
                    {
                        HoldRoom();
                    }
                },
                ObserveChildPressure = sample => paused.TrySetResult(sample),
                ChildRetryPause = ReplicationNodes.BeyondTheBound,
            });
        receiving = child;
        await child.OpenAsync().AsTask().WaitAsync(Bound);
        var prior = child.Position;
        try
        {
            // The large value needs a fresh receive buffer. The fifth
            // member grows the list of roots after the first four were prepared.
            using var batch = master.CreateWriteBatch();
            var length = receive ? 170_000 : 16;
            batch.Insert(PieceSchema.Of(2, 8, data: length));
            for (var key = 3; key <= 6; key++)
            {
                batch.Insert(PieceSchema.Of(key, 8));
            }

            var written = await batch.CommitAsync().AsTask().WaitAsync(Bound);
            var refusal = await paused.Task.WaitAsync(Bound);
            Assert.Equal(receive, refusal.DuringReceive);
            Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
            Assert.Equal(written.Position.Sequence, refusal.Sequence);
            Paused(child, prior, LatticeStatusReasonEnum.Memory);
            if (close)
            {
                await child.CloseAsync().AsTask().WaitAsync(Bound);
                Inactive(child, LatticeRoleEnum.Child, LatticeDatabaseStateEnum.Closed);
            }
            else
            {
                held!.Dispose();
                await child.WaitForPositionAsync(written.Position, Bound);
                Assert.Equal(LatticeStatusReasonEnum.None, child.GetLocalStatus().Reason);
                Assert.Equal(length, child.Set<PieceSchema.Piece>().Get(2L)?.Data?.Length);
            }
        }
        finally
        {
            held?.Dispose();
        }

        void HoldRoom()
        {
            var node = receiving!;
            held ??= node.HoldBudgetBacking(checked((int)(limit - node.Budget.Charged - 64)));
        }
    }

    [Fact]
    public async Task A_child_reports_the_limit_that_still_blocks_application_after_an_immediate_retry()
    {
        const int slots = RootSlotBudgetTests.PageSlots;
        const long limit = 3L * InstanceBudget.Segment;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await RootSlotBudgetTests.FillAsync(master, slots - 1);
        var suspended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource<ChildPressureSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var retry = new HeldEngineCallback();
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound, limit),
            new EngineTestInputs
            {
                RootPageLimit = 1,
                DisableBackgroundMaintenance = true,
                ChildRetryPause = ReplicationNodes.BeyondTheBound,
                AfterChildApplicationSuspended = () => suspended.TrySetResult(),
                ObserveChildPressure = sample =>
                {
                    paused.TrySetResult(sample);
                    retry.Hold();
                },
            });
        var reserved = await MaintenanceStep.RunAfterAdmissionAsync(child, parts => parts.Roots.Add(1));
        var prior = child.Position;
        using var application = child.SuspendApplying();
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(slots, 8));

        // Leave receipt alone. Only the first application lacks its estimate.
        await suspended.Task.WaitAsync(Bound);
        using var held = child.HoldBudgetBacking(checked((int)(limit - child.Budget.Charged - 64)));
        try
        {
            application.Dispose();
            var refusal = await paused.Task.WaitAsync(Bound);
            Assert.False(refusal.DuringReceive);
            Assert.Equal(LatticeLimitEnum.Memory, refusal.Limit);
            Paused(child, prior, LatticeStatusReasonEnum.Memory);
            held.Dispose();
            Assert.False(retry.HasContinued);
        }
        finally
        {
            retry.Release();
        }

        // Memory returned before the retry ticket. Only returning the slot can
        // wake the next attempt within the bound of the test.
        await Eventually.HoldsAsync(() => child.GetLocalStatus().Reason == LatticeStatusReasonEnum.RootSlots,
            "The child did not report the root slot shortage that now prevents application.");
        Paused(child, prior, LatticeStatusReasonEnum.RootSlots);
        await MaintenanceStep.RunAfterAdmissionAsync(child, parts =>
        {
            parts.Roots.Release(reserved);
            return true;
        });
        await child.WaitForPositionAsync(written.Position, Bound);
        Assert.Equal(LatticeStatusReasonEnum.None, child.GetLocalStatus().Reason);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get((long)slots));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_root_slot_pause_ends_on_progress_or_is_displaced_by_a_confirmed_loss(bool lose)
    {
        const int slots = RootSlotBudgetTests.PageSlots;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await RootSlotBudgetTests.FillAsync(master, slots - 1);
        var paused = new TaskCompletionSource<ChildPressureSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs
        {
            RootPageLimit = 1,
            DisableBackgroundMaintenance = true,
            ObserveChildPressure = sample => paused.TrySetResult(sample),
        });
        var reserved = await MaintenanceStep.RunAfterAdmissionAsync(child, parts => parts.Roots.Add(1));
        var prior = child.Position;
        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(slots, 8));
        var refusal = await paused.Task.WaitAsync(Bound);
        Assert.False(refusal.DuringReceive);
        Assert.Equal(LatticeLimitEnum.RootSlots, refusal.Limit);
        Paused(child, prior, LatticeStatusReasonEnum.RootSlots);
        if (lose)
        {
            // The paused receiver cannot notice a reset until its next receive.
            // A request makes the sender observe the loss independently.
            relay.Cut();
            var signal = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(slots + 1, 8)).AsTask();
            await child.FollowingTask!.WaitAsync(Bound);
            await Assert.ThrowsAsync<LatticeException>(() => signal.WaitAsync(Bound));
            var disconnected = child.GetLocalStatus();
            Assert.Equal(LatticeConnectionStateEnum.Disconnected, disconnected.Connection);
            Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, disconnected.Reason);
            Assert.Equal(prior, disconnected.Position);
            return;
        }

        await MaintenanceStep.RunAfterAdmissionAsync(child, parts =>
        {
            parts.Roots.Release(reserved);
            return true;
        });
        await child.WaitForPositionAsync(written.Position, Bound);
        Assert.Equal(LatticeStatusReasonEnum.None, child.GetLocalStatus().Reason);
    }

    private static void Paused(EngineDatabase child, LatticePosition prior, LatticeStatusReasonEnum reason)
    {
        var status = child.GetLocalStatus();
        Assert.Equal(prior, status.Position);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, status.State);
        Assert.Equal(LatticeConnectionStateEnum.Connected, status.Connection);
        Assert.Equal(reason, status.Reason);
        Assert.Equal(LatticeMaintenanceFailureEnum.None, status.MaintenanceFailure);
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(1L));
    }
}
