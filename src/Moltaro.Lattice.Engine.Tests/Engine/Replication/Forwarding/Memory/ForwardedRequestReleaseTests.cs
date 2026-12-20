using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A child releases the request of a forwarded write when its send ends, which may come after the reply has
// completed the call (docs/design/milestone-1-engine-contract.md, "Delivery evidence"), and sends its next Applied
// only after that release. A reading of the child's memory at rest therefore waits until the master has that
// Applied (ReplicationNodes.WaitForAcknowledgementAsync).
public sealed class ForwardedRequestReleaseTests
{
    // The send of the request is held once its bytes have left the socket, and the next Applied before it is sent.
    // The child applies the delete only once a wait for its position is registered: the child publishes the position
    // before it lets go of the estimate of applying it, and wakes that wait after.
    [Fact]
    public async Task A_forwarded_delete_completes_by_its_reply_while_its_request_is_charged_and_the_child_releases_it_before_its_next_Applied()
    {
        var requestSent = new HeldEngineCallback();
        var nextApplied = new HeldEngineCallback();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestLeft = false;
        long body = 0;
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildWriteAdmission = (_, call) => body = call.Request.BodyLength,
            AfterChildApplicationSuspended = () => received.TrySetResult(),
            ChildSocketSend = async (socket, bytes, cancellationToken) =>
            {
                var kinds = WireFrame.TakeAll(bytes.Span).Select(frame => frame.Kind).ToArray();
                if (Volatile.Read(ref requestLeft) && kinds.Contains(FrameKindEnum.Applied))
                {
                    await nextApplied.HoldAsync();
                }

                await LoopbackLink.SendAsync(socket, bytes, cancellationToken);
                if (kinds.Contains(FrameKindEnum.WriteRequest))
                {
                    Volatile.Write(ref requestLeft, true);
                    await requestSent.HoldAsync();
                }

                return bytes.Length;
            },
        });
        var pieces = child.Set<PieceSchema.Piece>();
        var stored = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8)).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(stored.Position, Bound);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);

        using (requestSent)
        using (nextApplied)
        {
            Task<LatticeWriteResult> deleting;
            Task applied;
            using (child.SuspendApplying())
            {
                deleting = pieces.DeleteAsync(1L).AsTask();
                await requestSent.ReachedAsync();
                await received.Task.WaitAsync(Bound);
                applied = child.WaitForPositionAsync(master.Position, Bound).AsTask();
            }

            await applied.WaitAsync(Bound);
            var deleted = await deleting.WaitAsync(Bound);
            var charged = child.Budget.Charged;

            Assert.True(deleted.Changed);
            Assert.False(requestSent.HasContinued, "The send of the request ended before the reply completed the delete.");
            Assert.True(body > 0);

            requestSent.Release();
            await nextApplied.ReachedAsync();
            Assert.Equal(charged - body, child.Budget.Charged);

            nextApplied.Release();
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            Assert.Equal(charged - body, child.Budget.Charged);
        }

        Assert.Null(pieces.Get(1L));
    }
}
