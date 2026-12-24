using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Diagnostics.StatusChecks;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Diagnostics;

public sealed class ReplicationStatusTests
{
    [Fact]
    public async Task Polling_adds_no_frames_and_one_batch_counts_once_until_both_children_acknowledge()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var first = await ReplicationNodes.OpenChildAsync(relay.Address, new EngineTestInputs { ChildSilenceTime = new ControlledTime() });
        await using var second = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        await Eventually.HoldsAsync(() => relay.FromChild.Any(frame => frame.Kind == FrameKindEnum.Applied),
            "The first child did not acknowledge readiness.");
        using var holdFirst = first.SuspendApplying();
        using var holdSecond = second.SuspendApplying();
        using var batch = master.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(1, 8));
        batch.Insert(PieceSchema.Of(2, 8));
        var committed = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        await Eventually.HoldsAsync(() => relay.ToChild.Any(frame => frame.Kind == FrameKindEnum.Transaction && frame.EndsABody),
            "The transaction was not delivered.");
        var payload = Assert.Single(relay.ToChild, frame => frame.Kind == FrameKindEnum.Transaction).Payload;
        Assert.True(payload.Length > 0);
        Assert.Equal((long)payload.Length, master.GetLocalStatus().PendingDeliveryBytes);
        Assert.True(master.InspectHeld().DeliveryCapacityBytes > payload.Length);
        Assert.NotEqual(committed.Position, first.Position);
        Assert.NotEqual(committed.Position, second.Position);
        Allocation(first, 0);
        Allocation(master, 0);
        holdFirst.Dispose();
        await first.WaitForPositionAsync(committed.Position, Bound);
        await Eventually.HoldsAsync(() => relay.FromChild.Count(frame => frame.Kind == FrameKindEnum.Applied) >= 2,
            "The first child did not acknowledge the batch.");
        Assert.All(relay.FromChild, frame => Assert.True(frame.Kind is FrameKindEnum.Hello or FrameKindEnum.Applied));
        Assert.Equal((long)payload.Length, master.GetLocalStatus().PendingDeliveryBytes);
        holdSecond.Dispose();
        await second.WaitForPositionAsync(committed.Position, Bound);
        await Eventually.HoldsAsync(() => master.Counters.PendingDeliveryBytes == 0, "Both acknowledgements did not arrive.");
        Assert.Equal(0L, master.GetLocalStatus().PendingDeliveryBytes);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("loss")]
    [InlineData("timeout")]
    public async Task A_confirmed_commit_names_what_ended_the_application_wait_even_after_the_caller_cancels(string end)
    {
        var time = new ControlledTime();
        using var cancellation = new CancellationTokenSource();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame => frame.Kind == FrameKindEnum.Transaction ? [] : [frame]);
        var synchronizationTimeout = TimeSpan.FromSeconds(7);
        var childOptions = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = relay.Address,
            SynchronizationTimeout = synchronizationTimeout,
        };
        await using var child = await ReplicationNodes.OpenChildAsync(childOptions, new EngineTestInputs { PositionWaitTime = time });
        var write = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8), cancellation.Token).AsTask();
        await Eventually.HoldsAsync(() => time.ArmedTimers == 1, "The confirmed commit did not begin its local wait.");
        var committed = master.Position;
        Assert.NotEqual(child.Position, committed);
        Assert.Equal(0, child.GetLocalStatus().QueuedWrites);
        await cancellation.CancelAsync();
        Assert.False(write.IsCompleted);
        if (end == "loss")
        {
            relay.Cut();
            await child.FollowingTask!.WaitAsync(Bound);
            var lost = child.GetLocalStatus();
            Assert.Equal(LatticeConnectionStateEnum.Disconnected, lost.Connection);
            Assert.Equal(LatticeStatusReasonEnum.ConnectionLost, lost.Reason);
        }
        else if (end == "close")
        {
            await child.CloseAsync().AsTask().WaitAsync(Bound);
        }
        else
        {
            time.Advance(synchronizationTimeout);
            Assert.Equal(1, time.DeliverDueTimers());
        }

        await ExpectCommittedAsync(write, committed, end);
    }

    internal static async Task ExpectCommittedAsync(Task write, LatticePosition position, string end)
    {
        var error = await Assert.ThrowsAsync<LatticeException>(() => write.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, error.Error);
        Assert.Equal(position, error.CommittedPosition);
        Assert.Contains(position.ToString(), error.Message);
        Assert.Contains("Do not submit", error.Message, StringComparison.OrdinalIgnoreCase);
        var cause = Assert.IsType<LatticeException>(error.InnerException);
        Assert.Equal(end is "close" or "fault" ? LatticeErrorEnum.Unavailable : LatticeErrorEnum.SynchronizationTimeout, cause.Error);
        var reason = end switch
        {
            "loss" => "lost",
            "timeout" => "within",
            _ => end,
        };
        Assert.Contains(reason, error.Message, StringComparison.OrdinalIgnoreCase);
        if (end != "timeout")
        {
            Assert.DoesNotContain("deadline", error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
