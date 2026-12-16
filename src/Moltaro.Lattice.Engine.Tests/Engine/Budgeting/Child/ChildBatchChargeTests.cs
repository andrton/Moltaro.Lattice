using Moltaro.Lattice.Access;
using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Child.Forwarding;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Child;

// A batch committed on a child returns the charge of its builder at the reply of its master, before the
// child applies the transaction of the batch: nothing of its input is needed any more. A child whose
// limit holds, beside what it holds at rest, the charge of the builder and half the sum of the encoded root
// of its member and the application of that transaction applies its own batch:
// - at its commit the request, the encoded root and a few bytes, fits beside the charge of the builder,
//   since the application takes more than the encoded root;
// - while that charge is held, the room for the application is half the application less the encoded root,
//   below the application;
// - once the reply returns the charge, the room is the charge and that half sum, at least the application.
// The figures are those of a second child of the same master, which applies the same transaction of the
// master.
public sealed class ChildBatchChargeTests
{
    private const long MasterLimit = 64L * Segment;
    private const int Data = 200_000;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disposal_leaves_the_pending_batch_charged_and_only_cancellation_before_take_withdraws_it(bool beforeTake)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        var source = master.Set<PieceSchema.Piece>();
        var piece = PieceSchema.Of(1, 8);
        var original = await source.InsertAsync(piece);
        using var held = new HeldEngineCallback();
        using var token = new CancellationTokenSource();
        var allocator = new CountingNativeAllocator();
        ChildSender? sender = null;
        long body = 0;
        long arrays = 0;
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            Allocator = allocator,
            DisableBackgroundMaintenance = true,
            BeforeChildFollowing = beforeTake ? held.Hold : null,
            BeforeChildWriteAdmission = (queue, call) =>
            {
                sender = queue;
                body = call.Request.BodyLength;
                arrays = call.RequestBytes - call.Request.BodyLength;
            },
            BeforeChildSendAdmission = bytes =>
            {
                if (!beforeTake && WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest))
                {
                    held.Hold();
                }
            },
        });

        var pieces = child.Set<PieceSchema.Piece>();
        var idle = ExpectAtRest(child, allocator).Charged;
        var batch = child.CreateWriteBatch();
        var update = pieces.CreateUpdate(1L);
        var command = update.Assign("Name", "new");
        var input = BuilderEstimate + UpdateEstimate(child, update);
        batch.Update(update);
        Assert.Equal(idle + input, child.Budget.Charged);

        using (held)
        {
            var writing = batch.CommitAsync(token.Token).AsTask();
            await held.ReachedAsync(writing);
            Assert.Equal(beforeTake ? 1 : 0, sender!.QueuedCount);
            Assert.True(body > 0);
            Assert.Equal(idle + input + body + arrays, child.Budget.Charged);

            batch.Dispose();

            Assert.False(held.HasContinued);
            Assert.False(writing.IsCompleted);
            Assert.Equal(idle + input + body + arrays, child.Budget.Charged);
            Assert.Throws<InvalidOperationException>(() => command.Changed);
            ExpectSubmitted(batch);
            Assert.Equal(original.Position, master.Position);
            await token.CancelAsync();
            if (beforeTake)
            {
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
                Assert.Equal(token.Token, cancelled.CancellationToken);
                Assert.Equal(0, sender.QueuedCount);
                Assert.False(held.HasContinued);
                Assert.Equal(idle, child.Budget.Charged);
                batch.Dispose();
                Assert.Equal(idle, child.Budget.Charged);
                Assert.Throws<InvalidOperationException>(() => command.Changed);
                Assert.Equal(original.Position, master.Position);

                // A later request passes the withdrawn one once the sender starts.
                held.Release();
                var later = await pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask().WaitAsync(Bound);
                Assert.Equal(original.Position.Sequence + 1, later.Position.Sequence);
                Assert.Equal(piece.Name, source.Get(1L)?.Name);
                Assert.Equal(piece.Name, pieces.Get(1L)?.Name);
                Assert.Throws<InvalidOperationException>(() => command.Changed);
            }
            else
            {
                Assert.False(writing.IsCompleted);
                held.Release();
                var result = await writing.WaitAsync(Bound);
                Assert.True(result.Changed);
                Assert.Equal(result.Position, master.Position);
                Assert.Equal(result.Position, child.Position);
                Assert.Equal("new", source.Get(1L)?.Name);
                Assert.Equal("new", pieces.Get(1L)?.Name);
                Assert.True(command.Changed);
                batch.Dispose();
                Assert.True(command.Changed);
            }
        }

        ExpectSubmitted(batch);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        ExpectAtRest(child, allocator);
        GC.KeepAlive(batch);
    }

    private static void ExpectSubmitted(ILatticeWriteBatch batch)
    {
        Assert.Equal(1, batch.Count);
        Assert.Throws<InvalidOperationException>(() => batch.Delete<PieceSchema.Piece>(3L));
        Assert.Throws<InvalidOperationException>(() => { _ = batch.CommitAsync(); });
        Assert.Throws<InvalidOperationException>(() => { _ = batch.CommitAsync(new LatticeSession()); });
    }

    [Fact]
    public async Task A_batch_committed_on_a_child_returns_its_charge_at_the_reply_and_the_child_applies_it_within_its_limit()
    {
        await using var master = await OpenAsync(MasterLimit, new CountingNativeAllocator(), listen: true);
        var ready = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(1, 8));
        var member = PieceSchema.Of(2, 8, data: Data);

        long rest;
        long apply;
        long builder;
        long encoded;
        {
            await using var control = await OpenChildAsync(master, MasterLimit);
            await control.WaitForPositionAsync(ready.Position, Bound);
            control.DrainRetired();
            rest = control.InspectHeld().Charged;
            builder = BuilderEstimate + MemberEstimate(control, member);
            encoded = MemberEstimate(control, member) - BatchInputCharge.PerMemberBytes;
            control.ResetBudgetPeak();
            var batch = master.CreateWriteBatch();
            batch.Insert(member);
            var applied = await batch.CommitAsync().AsTask().WaitAsync(Bound);
            await control.WaitForPositionAsync(applied.Position, Bound);
            apply = control.InspectHeld().Peak - rest;
            await master.Set<PieceSchema.Piece>().DeleteAsync(2L).AsTask().WaitAsync(Bound);
        }

        master.DrainRetired();
        Assert.True(apply >= encoded, $"The application takes {apply} bytes, less than the encoded root of {encoded}.");
        var limit = (rest + builder + ((encoded + apply) / 2)) / 8 * 8;
        var allocator = new CountingNativeAllocator();
        await using var child = await OpenChildAsync(master, limit, allocator);
        await child.WaitForPositionAsync(master.Position, Bound);
        child.DrainRetired();
        Assert.Equal(rest, child.InspectHeld().Charged);

        var own = child.CreateWriteBatch();
        own.Insert(member);
        var written = await own.CommitAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(written.Position, child.Position);
        Assert.Equal(Data, child.Set<PieceSchema.Piece>().Get(2L)?.Data?.Length);
        await ReplicationNodes.WaitForAcknowledgementAsync(master);
        ExpectAtRest(child, allocator);
    }

    // A child whose wait for the application of a write it forwarded ends well within the bound of the
    // tests: a batch the child cannot apply ends in SynchronizationTimeout.
    private static Task<EngineDatabase> OpenChildAsync(EngineDatabase master, long limit, CountingNativeAllocator? allocator = null)
    {
        var options = new LatticeDatabaseOptions
        {
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri,
            OpenTimeout = ReplicationNodes.BeyondTheBound,
            MemoryLimit = limit,
            SynchronizationTimeout = TimeSpan.FromSeconds(4),
        };
        return ReplicationNodes.OpenChildAsync(options,
            new EngineTestInputs { Allocator = allocator ?? new CountingNativeAllocator(), DisableBackgroundMaintenance = true });
    }
}
