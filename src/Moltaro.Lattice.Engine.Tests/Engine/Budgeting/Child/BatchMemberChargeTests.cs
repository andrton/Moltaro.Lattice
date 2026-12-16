using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Child;

// The members of a batch a child forwards are charged once: the request refers to the roots the builder exported and
// charged at Add, so while it is sent the child charges the builder's charge and the head of the request, the body
// beyond the roots. The charge passes to the request and returns to rest after the reply, after a disposal of the
// batch or the end of the connection before the reply, and after a refusal while the request is still being sent.
public sealed class BatchMemberChargeTests
{
    private const int First = 100_000;

    private const int Second = 150_000;

    // A master that loads its child and refuses a request of more than this at its first frame.
    private const long MasterLimit = 4L * Segment;

    [Theory]
    [InlineData("reply")]
    [InlineData("disposal")]
    [InlineData("connection")]
    public async Task A_forwarded_batch_charges_its_builder_and_the_head_of_its_request_while_it_is_sent_and_returns_to_rest(string end)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var ready = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        await using var link = HeldChildLink.Start(master.ListenUri!);
        using var held = new HeldEngineCallback();
        var allocator = new CountingNativeAllocator();
        long body = 0;
        await using var child = await ReplicationNodes.OpenChildAsync(link.Address, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildWriteAdmission = (_, call) => body = call.Request.BodyLength,
            BeforeChildSendAdmission = bytes =>
            {
                if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest))
                {
                    held.Hold();
                }
            },
        });
        await child.WaitForPositionAsync(ready.Position, Bound);
        var idle = ExpectAtRest(child, allocator).Charged;
        PieceSchema.Piece[] members = [PieceSchema.Of(2, 8, data: First), PieceSchema.Of(3, 8, data: Second)];
        var batch = child.CreateWriteBatch();
        foreach (var member in members)
        {
            batch.Insert(member);
        }

        var builder = BuilderEstimate + members.Sum(member => MemberEstimate(child, member));
        var roots = members.Sum(member => MemberEstimate(child, member) - BatchInputCharge.PerMemberBytes);
        Assert.Equal(idle + builder, child.Budget.Charged);

        Task<LatticeWriteResult> writing;
        using (held)
        {
            writing = batch.CommitAsync().AsTask();
            await held.ReachedAsync(writing);
            var head = body - roots;
            Assert.InRange(head, 1, Protocol.MaxDataPayload);
            Assert.Equal(idle + builder + head, child.Budget.Charged);

            if (end == "disposal")
            {
                batch.Dispose();
                Assert.Equal(idle + builder + head, child.Budget.Charged);
            }
            else if (end == "connection")
            {
                link.Cut();
            }
        }

        if (end == "connection")
        {
            await Assert.ThrowsAsync<LatticeException>(() => writing.WaitAsync(Bound));
            await child.FollowingTask!.WaitAsync(Bound);
        }
        else
        {
            var written = await writing.WaitAsync(Bound);
            Assert.Equal(Second, child.Set<PieceSchema.Piece>().Get(3L)?.Data?.Length);
            Assert.Equal(written.Position, master.Position);
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
        }

        ExpectAtRest(child, allocator);
        GC.KeepAlive(batch);
    }

    [Fact]
    public async Task A_forwarded_batch_refused_at_its_first_frame_keeps_its_members_charged_until_its_send_ends_and_returns_to_rest()
    {
        const int Mebibyte = 1024 * 1024;
        await using var master = await OpenAsync(MasterLimit, new CountingNativeAllocator(), listen: true);
        using var held = new HeldEngineCallback();
        var allocator = new CountingNativeAllocator();
        long body = 0;
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildWriteAdmission = (_, call) => body = call.Request.BodyLength,
            BeforeChildSendAdmission = HeldChildLink.HoldAfterFirstSend(held),
        });
        var idle = ExpectAtRest(child, allocator).Charged;

        // A body above the master's limit, which the master refuses at its first frame and drops the rest of.
        PieceSchema.Piece[] members = [PieceSchema.Of(2, 8, data: 9 * Mebibyte), PieceSchema.Of(3, 8, data: 9 * Mebibyte)];
        var batch = child.CreateWriteBatch();
        foreach (var member in members)
        {
            batch.Insert(member);
        }

        var builder = BuilderEstimate + members.Sum(member => MemberEstimate(child, member));
        var roots = members.Sum(member => MemberEstimate(child, member) - BatchInputCharge.PerMemberBytes);

        using (held)
        {
            var refused = await Assert.ThrowsAsync<LatticeException>(() => batch.CommitAsync().AsTask().WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.WriteRejected, refused.Error);
            Assert.Equal(LatticeLimitEnum.Memory, refused.Limit);
            await held.ReachedAsync();
            Assert.True(body > MasterLimit);

            // The sender still reads the members: their bytes stay charged, beside at most the rest of the
            // builder's charge and the head of the request.
            var sending = child.Budget.Charged;
            Assert.InRange(sending, idle + body, idle + builder + body - roots);

            batch.Dispose();
            Assert.Equal(sending, child.Budget.Charged);
        }

        await Eventually.HoldsAsync(() => child.Budget.Charged == idle, "The child did not release the request once its send ended.");
        ExpectAtRest(child, allocator);
        Assert.Null(master.Set<PieceSchema.Piece>().Get(2L));
        Assert.Equal(LatticeDatabaseStateEnum.Ready, child.State);
        GC.KeepAlive(batch);
    }
}
