using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Batches;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;

// A confirmed commit has its own local wait. Neither a late cancellation
// nor another call losing the connection may make that commit uncertain.
public sealed class ForwardingApplicationTests
{
    [Theory]
    [InlineData("already applied")]
    [InlineData("apply while waiting")]
    [InlineData("session timeout")]
    [InlineData("database timeout")]
    [InlineData("fault")]
    [InlineData("another write expires")]
    public async Task A_confirmed_update_advances_the_session_and_only_exposes_results_after_local_application(string end)
    {
        var forwarding = new ControlledTime();
        var local = new ControlledTime();
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var beforeWait = new HeldEngineCallback();
        using var token = new CancellationTokenSource();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var original = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var relay = FrameRelay.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            DeliveryTime = forwarding,
            PositionWaitTime = local,
            AfterChildApplicationSuspended = () => parked.TrySetResult(),
            BeforeChildApplicationWait = end == "already applied" ? beforeWait.Hold : null,
        });
        using var suspension = child.SuspendApplying();
        using var publication = end == "fault" ? HeldPublication.Arm(child, PublicationPointEnum.BeforePosition) : null;
        var session = new LatticeSession(original.Position)
        {
            SynchronizationTimeout = end == "database timeout" ? null : 3 * Interval,
        };
        var update = child.Set("Piece").CreateUpdate(1L);
        var command = update.Assign("Name", "new");
        var writing = OwnThread.Run(() => update.CommitAsync(session, token.Token).AsTask()).Unwrap();
        using (beforeWait)
        {
            if (end == "already applied")
            {
                await beforeWait.ReachedAsync(writing);
                suspension.Dispose();
                await Eventually.AtAsync(child, master.Position);
                Assert.Equal(0, local.ArmedTimers);
                await ReplicationNodes.WaitForAcknowledgementAsync(master);
            }
            else
            {
                await Eventually.HoldsAsync(() => local.ArmedTimers == 1, "The child did not begin its local wait.");
            }

            await Eventually.HoldsAsync(() => forwarding.ArmedTimers == 0, "A settled send and reply kept their deadline.");
            forwarding.Advance(2 * Interval);
            Assert.Equal(0, forwarding.DeliverDueTimers());
            await token.CancelAsync();
            Assert.False(writing.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => command.Changed);
        }

        var committed = master.Position;
        Assert.Equal(original.Position.Sequence + 1, committed.Sequence);
        Assert.Equal("new", master.Set<PieceSchema.Piece>().Get(1L)?.Name);
        if (end is "already applied" or "apply while waiting")
        {
            suspension.Dispose();
            var result = await writing.WaitAsync(Bound);
            Assert.Equal(committed, result.Position);
            Assert.Equal(committed, child.Position);
            Assert.True(command.Changed);
        }
        else
        {
            if (publication is not null)
            {
                suspension.Dispose();
                await publication.ReachedAsync();
                publication.Fail();
            }
            else if (end == "another write expires")
            {
                await parked.Task.WaitAsync(Bound);
                Assert.Equal(original.Position, child.Position);
                var later = child.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(2, 8)).AsTask();
                await Eventually.HoldsAsync(() => relay.ToChild.Any(frame => frame.Kind == FrameKindEnum.WriteReply
                    && frame.CorrelationId == 2), "The second reply did not reach the suspended follower.");
                forwarding.Advance(Interval);
                Assert.Equal(1, forwarding.DeliverDueTimers());
                await ExpectFailureAsync(later, LatticeErrorEnum.IndeterminateOutcome);
                await child.FollowingTask!.WaitAsync(Bound);
                Assert.NotNull(master.Set<PieceSchema.Piece>().Get(2L));
            }
            else
            {
                local.Advance((session.SynchronizationTimeout ?? TimeSpan.FromSeconds(10)) - Tick);
                Assert.Equal(0, local.DeliverDueTimers());
                Assert.False(writing.IsCompleted);
                local.Advance(Tick);
                Assert.Equal(1, local.DeliverDueTimers());
            }

            var failure = await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
            Assert.Equal(committed, failure.CommittedPosition);
            Assert.Contains("Do not submit", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Throws<InvalidOperationException>(() => command.Changed);
        }

        Assert.Equal(committed, session.MinPosition);
    }
}
