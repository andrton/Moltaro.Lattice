using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A real reply reaches the child with no room to copy it. The relay passes it whole (null)
// or cuts it after the first body byte, leaving room for zero pieces or just the first.
// The transaction and Closed must stay behind the reply, even when both have already arrived.
public sealed class ChildReplyBudgetTests
{
    [Theory]
    [InlineData(null, "commit")]
    [InlineData(0, "commit")]
    [InlineData(1, "commit")]
    [InlineData(null, "duplicate")]
    [InlineData(1, "duplicate")]
    [InlineData(1, "close child")]
    [InlineData(0, "deadline")]
    [InlineData(1, "deadline")]
    [InlineData(1, "late decision")]
    public async Task A_child_with_a_full_budget_preserves_the_reply_ahead_of_the_transaction_and_Closed(int? acceptedPieces, string end)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var source = master.Set<PieceSchema.Piece>();
        var initial = await source.InsertAsync(PieceSchema.Of(1, 8));
        var filled = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        EngineDatabase? receiving = null;
        var added = 0UL;
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
        {
            if (frame.Kind != FrameKindEnum.WriteReply)
            {
                return [frame.WithStreamSequence(frame.StreamSequence + added)];
            }

            var room = acceptedPieces == 1 ? RuntimeLayout.ArrayBytes(typeof(byte), 1) : 0;
            filled.SetResult(LeaveAbout(receiving!, room, out _));
            if (acceptedPieces is null)
            {
                return [frame];
            }

            var frames = ForwardPayload.Frames(frame.Kind, frame.CorrelationId, frame.StreamSequence,
                ForwardPayload.BodyOf([frame]), framePayload: sizeof(ulong) + 1);
            added = (ulong)frames.Count - 1;
            return frames;
        });

        var allocator = new CountingNativeAllocator();
        var time = new ControlledTime();
        var application = acceptedPieces is null && end == "commit" ? new ControlledTime() : null;
        using var decision = new HeldEngineCallback();
        var pressure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transaction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var child = await ReplicationNodes.OpenChildAsync(
            ReplicationNodes.ChildOptions(relay.Address, ReplicationNodes.BeyondTheBound, 4L * Segment),
            new EngineTestInputs
            {
                Allocator = allocator,
                DeliveryTime = time,
                PositionWaitTime = application,
                BeforeChildEvidenceDecision = end == "late decision" ? _ => decision.Hold() : null,
                DisableBackgroundMaintenance = true,
                ChildRetryPause = ReplicationNodes.BeyondTheBound,
                ObserveChildPressure = _ => pressure.TrySetResult(),
                BeforeChildTransactionFrame = (_, _) => transaction.TrySetResult(),
            });
        receiving = child;
        var local = child.Set<PieceSchema.Piece>();
        using var suspension = application is null ? null : child.SuspendApplying();
        var writing = local.InsertAsync(PieceSchema.Of(end == "duplicate" ? 1 : 2, 16)).AsTask();
        using var held = await filled.Task.WaitAsync(Bound);
        var position = master.Position;
        Assert.Equal(initial.Position.Sequence + (end == "duplicate" ? 0UL : 1UL), position.Sequence);

        // A whole reply can be read in place. In that case the first signal can be the
        // transaction itself, or completion of the refused call.
        var closing = end == "close child" ? Task.CompletedTask : master.CloseAsync().AsTask();
        await Task.WhenAny(pressure.Task, transaction.Task, writing).WaitAsync(Bound);
        if (acceptedPieces is not null)
        {
            Assert.True(pressure.Task.IsCompleted);
            Assert.False(transaction.Task.IsCompleted);
            Assert.False(writing.IsCompleted);
            Assert.Equal(initial.Position, child.Position);
            Assert.Null(local.Get(2L));
            Assert.DoesNotContain(Acknowledged.By(relay), sequence => sequence > initial.Position.Sequence);
            Assert.Equal(acceptedPieces.Value, child.InspectHeld().Arrays.Count(array => array.Owner == "MessageAssembler"));
        }
        else if (end == "duplicate")
        {
            await ForwardingDeadline.ExpectFailureAsync(writing, LatticeErrorEnum.DuplicateKey);
        }
        else
        {
            // Pressure alone could mean the reply itself is stuck waiting for a copy.
            // Only a confirmed commit can start the separate wait for application.
            await Eventually.HoldsAsync(() => application!.ArmedTimers == 1,
                "The child did not confirm the whole reply with its budget full.");
            Assert.Equal(initial.Position, child.Position);
            Assert.False(writing.IsCompleted);
        }

        if (end == "close child")
        {
            await child.CloseAsync().AsTask().WaitAsync(Bound);
            var unknown = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, unknown.Error);
            allocator.ExpectEverythingReturned();
            return;
        }

        var deadline = TimeSpan.FromSeconds(30);

        // A refusal read in place has ended the call, and nothing holds the child back: it may pause already, by the clock as it stands.
        if (!writing.IsCompleted)
        {
            time.Advance(deadline - ForwardingDeadline.Tick);
        }

        if (end is "deadline" or "late decision")
        {
            using (decision)
            {
                await Eventually.HoldsAsync(() => relay.ToChild.Any(frame => frame.Kind == FrameKindEnum.Closed),
                    "The master did not send Closed behind the blocked reply.");
                if (end == "late decision")
                {
                    held.Dispose();
                    await decision.ReachedAsync(writing);
                }

                time.Advance(ForwardingDeadline.Tick);
                Assert.Equal(1, time.DeliverDueTimers());
                await ForwardingDeadline.ExpectFailureAsync(writing, LatticeErrorEnum.IndeterminateOutcome);
                if (end == "late decision")
                {
                    Assert.False(decision.HasContinued);
                    Assert.False(child.FollowingTask!.IsCompleted);
                    Assert.Contains(child.InspectHeld().Arrays, array => array.Owner == "MessageAssembler");
                }
            }

            await ReplicationNodes.PausesAsync(child, time);
            Assert.False(transaction.Task.IsCompleted);
            Assert.Equal(initial.Position, child.Position);
            Assert.Null(local.Get(2L));
            held.Dispose();
            await closing.WaitAsync(Bound);
            Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "MessageAssembler");
            return;
        }

        held.Dispose();
        suspension?.Dispose();
        await closing.WaitAsync(Bound);
        await ReplicationNodes.PausesAsync(child, time);
        Assert.Contains(relay.ToChild, frame => frame.Kind == FrameKindEnum.Closed);
        Assert.Equal(position, child.Position);
        if (end == "duplicate")
        {
            var refusal = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.DuplicateKey, refusal.Error);
            Assert.Equal(8, local.Get(1L)?.Name.Length);
        }
        else
        {
            Assert.Equal(16, local.Get(2L)?.Name.Length);
            var result = await writing.WaitAsync(Bound);
            Assert.True(result.Changed);
            Assert.Equal(position, result.Position);
        }

        Assert.Single(relay.FromChild, frame => frame.Kind == FrameKindEnum.WriteRequest);
        await Settled.WaitAsync(master, child);
        Assert.DoesNotContain(ExpectAtRest(child, allocator).Arrays, array => array.Owner == "MessageAssembler");
    }
}
