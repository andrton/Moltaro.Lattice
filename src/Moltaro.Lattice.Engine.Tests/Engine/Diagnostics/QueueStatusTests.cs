using System.Net.Sockets;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Writes;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Diagnostics.StatusChecks;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.ForwardingDeadline;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Diagnostics;

public sealed class QueueStatusTests
{
    [Fact(Skip = Pending)]
    public async Task The_master_counts_admitted_writes_once_until_decided_and_excludes_a_session_still_waiting()
    {
        var persistence = new HeldPersistence();
        await using var master = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs
        {
            Persistence = persistence,
            DisableBackgroundMaintenance = true,
        });
        var pieces = master.Set<PieceSchema.Piece>();
        using var token = new CancellationTokenSource();
        var later = new LatticeSession(new LatticePosition(master.Position.History, 1000)) { SynchronizationTimeout = Bound };
        var waiting = pieces.InsertAsync(PieceSchema.Of(1, 8), later, token.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.Equal(0, master.GetLocalStatus().QueuedWrites);

        try
        {
            var dispatched = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
            await persistence.NextAsync();
            Assert.Equal(1, master.GetLocalStatus().QueuedWrites);
            var withdrawn = pieces.InsertAsync(PieceSchema.Of(3, 8), token.Token).AsTask();
            using var batch = master.CreateWriteBatch();
            batch.Insert(PieceSchema.Of(4, 8));
            batch.Insert(PieceSchema.Of(5, 8));
            var queued = batch.CommitAsync().AsTask();
            var active = master.GetLocalStatus();
            Assert.Equal(3, active.QueuedWrites);
            Budget(master.Budget, active);
            await token.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn.WaitAsync(Bound));
            Assert.Equal(2, master.GetLocalStatus().QueuedWrites);
            persistence.ReleaseAll();
            await Task.WhenAll(dispatched, queued).WaitAsync(Bound);
            Assert.Equal(0, master.GetLocalStatus().QueuedWrites);
            Assert.Equal(2, persistence.Commits.Count);
        }
        finally
        {
            persistence.ReleaseAll();
        }
    }

    [Fact(Skip = Pending)]
    public async Task Withdrawal_in_the_middle_and_expiry_before_take_leave_a_live_link_and_a_younger_batch()
    {
        using var held = new HeldEngineCallback();
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(master.ListenUri!), new EngineTestInputs
        {
            DeliveryTime = time,
            BeforeChildFollowing = held.Hold,
        });
        using (held)
        {
            await held.ReachedAsync();
            using var token = new CancellationTokenSource();
            var pieces = child.Set<PieceSchema.Piece>();
            var due = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            var middle = pieces.InsertAsync(PieceSchema.Of(2, 8), token.Token).AsTask();
            time.Advance(Interval - Tick);
            using var batch = child.CreateWriteBatch();
            batch.Insert(PieceSchema.Of(3, 8));
            batch.Insert(PieceSchema.Of(4, 8));
            var younger = batch.CommitAsync().AsTask();
            Assert.Equal(3, child.GetLocalStatus().QueuedWrites);
            await token.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => middle.WaitAsync(Bound));
            Assert.Equal(2, child.GetLocalStatus().QueuedWrites);
            time.Advance(Tick);
            Assert.Equal(1, time.DeliverDueTimers());
            await ExpectFailureAsync(due, LatticeErrorEnum.Unavailable);
            var active = child.GetLocalStatus();
            Assert.Equal(1, active.QueuedWrites);
            Assert.Equal(LatticeConnectionStateEnum.Connected, active.Connection);
            Assert.Equal(LatticeStatusReasonEnum.None, active.Reason);
            Assert.False(held.HasContinued);
            held.Release();
            await younger.WaitAsync(Bound);
            Assert.Equal(0, child.GetLocalStatus().QueuedWrites);
            Assert.Equal(new long[] { 3, 4 }, pieces.Enumerate().Select(piece => piece.Id).Order());
        }
    }

    [Theory(Skip = Pending)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_send_awaiting_completion_stays_out_of_the_queue_through_close_or_a_link_deadline(bool close)
    {
        using var held = new HeldEngineCallback();
        var time = new ControlledTime();
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var relay = FrameRelay.Start(master.ListenUri!, frame =>
            frame.Kind is FrameKindEnum.WriteReply or FrameKindEnum.Transaction ? [] : [frame]);
        await using var child = await ReplicationNodes.OpenChildAsync(Options(relay.Address), new EngineTestInputs
        {
            DeliveryTime = time,
            ChildSocketSend = SendAsync,
        });
        using (held)
        {
            var pieces = child.Set<PieceSchema.Piece>();
            var sent = pieces.InsertAsync(PieceSchema.Of(1, 8)).AsTask();
            await held.ReachedAsync(sent);
            await Eventually.HoldsAsync(() => relay.FromMaster.Any(frame => frame.Kind == FrameKindEnum.WriteReply),
                "The peer did not receive the complete request.");
            Assert.Equal(0, child.GetLocalStatus().QueuedWrites);
            time.Advance(Interval / 2);
            var unsent = Enumerable.Range(2, 64).Select(id => pieces.InsertAsync(PieceSchema.Of(id, 8)).AsTask()).ToArray();
            Allocation(child, unsent.Length);
            var following = child.FollowingTask!;
            Task? closing = null;
            if (close)
            {
                closing = child.CloseAsync().AsTask();
                Inactive(child, LatticeRoleEnum.Child, LatticeDatabaseStateEnum.Closed);
                Assert.False(closing.IsCompleted);
            }
            else
            {
                time.Advance(Interval / 2);
                Assert.Equal(1, time.DeliverDueTimers());
                await Eventually.HoldsAsync(() => child.GetLocalStatus().Connection == LatticeConnectionStateEnum.Disconnected,
                    "The active deadline did not end the link.");
                Assert.Equal(LatticeStatusReasonEnum.WriteTimeout, child.GetLocalStatus().Reason);
            }

            Assert.False(held.HasContinued);
            held.Release();
            await following.WaitAsync(Bound);
            await ExpectFailureAsync(sent, LatticeErrorEnum.IndeterminateOutcome);
            foreach (var request in unsent)
            {
                await ExpectFailureAsync(request, LatticeErrorEnum.Unavailable);
            }

            if (closing is not null)
            {
                await closing.WaitAsync(Bound);
                Inactive(child, LatticeRoleEnum.Child, LatticeDatabaseStateEnum.Closed);
            }
            else
            {
                var settled = child.GetLocalStatus();
                Assert.Equal(0, settled.QueuedWrites);
                Assert.Equal(LatticeStatusReasonEnum.WriteTimeout, settled.Reason);
            }
        }

        async ValueTask<int> SendAsync(Socket socket, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            await LoopbackLink.SendAsync(socket, bytes, token);
            if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest))
            {
                await held.HoldAsync();
            }

            return bytes.Length;
        }
    }
}
