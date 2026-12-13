using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Batches;

[Collection<ForcedGarbageCollectionCollection>]
public sealed class CompositeInputTests
{
    private const int Characters = 70_000;

    [Theory(Skip = TestSupport.CompositeKeys.Pending)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_batch_charges_the_retained_key_until_disposal_and_releases_both_input_and_budget(bool forwarded)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(CompositeRow.Schema());
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var node = forwarded ? child : master;
        var budget = node.Budget;
        var idle = budget.Charged;
        using var small = node.CreateWriteBatch();
        small.Delete<CompositeRow>(PrimaryKey.Create(1, "x", 2L, Guid.Empty, 3));
        var minimum = budget.Charged - idle;
        small.Dispose();
        Assert.Equal(idle, budget.Charged);

        using var large = node.CreateWriteBatch();
        var input = AddWideDelete(large);
        var charge = budget.Charged - idle;
        Assert.True(charge > minimum);
        Assert.True(charge >= Characters * sizeof(char));
        large.Dispose();
        Assert.Equal(idle, budget.Charged);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(input.IsAlive);
        GC.KeepAlive(large);

        foreach (var extra in new[] { -1, 0, 1 })
        {
            var held = budget.Limit - idle - charge - extra;
            budget.Reserve(held);
            try
            {
                using var batch = node.CreateWriteBatch();
                if (extra < 0)
                {
                    var error = Assert.Throws<LatticeException>(() => AddWideDelete(batch));
                    Assert.Equal(LatticeErrorEnum.WriteRejected, error.Error);
                    Assert.Equal(LatticeLimitEnum.Memory, error.Limit);
                    Assert.Equal(0, batch.Count);
                }
                else
                {
                    AddWideDelete(batch);
                    Assert.Equal(1, batch.Count);
                    Assert.Equal(idle + held + charge, budget.Charged);
                }

                batch.Dispose();
                Assert.Equal(idle + held, budget.Charged);
            }
            finally
            {
                budget.Release(held);
            }
        }
    }

    [Fact(Skip = TestSupport.CompositeKeys.Pending)]
    public async Task After_the_sender_moves_on_the_unanswered_request_stays_charged_until_the_reply()
    {
        using var answer = new HeldEngineCallback();
        using var nextSend = new HeldEngineCallback();
        await using var master = await ReplicationNodes.OpenMasterAsync(CompositeRow.Schema(), new EngineTestInputs
        {
            BeforeMasterReplyDrain = async _ => await answer.HoldAsync(),
        });
        WeakReference? request = null;
        WeakReference? payload = null;
        long body = 0;
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!, new EngineTestInputs
        {
            DisableBackgroundMaintenance = true,
            BeforeChildWriteAdmission = (_, call) =>
            {
                if (request is null)
                {
                    request = new WeakReference(call.Request);
                    payload = call.Request.WatchFirstPayload();
                    body = call.Request.BodyLength;
                }
            },
            ChildSocketSend = async (socket, bytes, cancellationToken) =>
            {
                if (WireFrame.TakeAll(bytes.Span).Any(frame => frame.Kind == FrameKindEnum.WriteRequest && frame.CorrelationId == 2))
                {
                    await nextSend.HoldAsync();
                }

                await LoopbackLink.SendAsync(socket, bytes, cancellationToken);
                return bytes.Length;
            },
        });

        using (answer)
        using (nextSend)
        using (var batch = child.CreateWriteBatch())
        {
            var idle = child.Budget.Charged;
            var input = AddWideDelete(batch);
            var held = child.Budget.Charged - idle;
            var first = batch.CommitAsync().AsTask();
            await answer.ReachedAsync(first);
            batch.Dispose();
            // Batch kind, minimum and count, then member kind, type and condition,
            // three eight-byte integers, one Guid and a length-prefixed UTF-8 string.
            Assert.Equal(6 + 6 + 3 * 8 + 16 + 4 + Characters, body);
            Assert.True(child.Budget.Charged >= idle + held + body);

            // The one sender reaching the second request proves the first send has
            // finished. Neither write has received its reply from the master.
            var second = child.Set("Row").DeleteAsync(PrimaryKey.Create(2, "other", 2, Guid.Empty, 3)).AsTask();
            await nextSend.ReachedAsync(second);
            Assert.False(answer.HasContinued);
            Assert.False(first.IsCompleted);
            GC.Collect();
            Assert.True(request!.IsAlive);
            Assert.True(payload!.IsAlive);
            Assert.True(child.Budget.Charged >= idle + held + body);
            answer.Release();
            nextSend.Release();
            await Task.WhenAll(first, second).WaitAsync(Bound);
            await ReplicationNodes.WaitForAcknowledgementAsync(master);
            Assert.Equal(idle, child.Budget.Charged);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.False(request.IsAlive);
            Assert.False(payload.IsAlive);
            Assert.False(input.IsAlive);
            GC.KeepAlive(first);
            GC.KeepAlive(batch);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AddWideDelete(ILatticeWriteBatch batch)
    {
        var text = new string('s', Characters);
        batch.Delete("Row", PrimaryKey.Create(1, text, 2L, Guid.Empty, 3));
        return new WeakReference(text);
    }
}
