using Moltaro.Lattice.Access.Batches;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.Storage.Budgeting;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Budgeting.Child;

// A single update reserves the unit and its commands first, then its encoded request.
// A batch already owns its input before CommitAsync. Observe the charge at refusal to
// distinguish the two reservations, which both report WriteRejected with Memory.
public sealed class ForwardedCancellationBudgetTests
{
    // One assignment to Name. Count, two numeric type markers, opcode, field ordinal, UTF-8 length and ASCII bytes.
    private const int Name = 32 * 1024;
    private const int Commands = 4 + 2 + 1 + 4 + 4 + Name;

    // Kind, type id, absent revision, key type and Int64 key. The update adds the command body
    // length. The operation ID and the time left precede the absent minimum position. A batch adds
    // its kind and count and a second member, a delete.
    private const int Member = 1 + 4 + 1 + 1 + 8;
    private const int SingleBody = 32 + 8 + 1 + Member + 8 + Commands;
    private const int BatchBody = 1 + 4 + SingleBody + Member;

    // The array of the entity types of the two members, which the request of the batch charges beside its body
    // (ForwardedCall.RequestBytes); with no root it keeps no references.
    private static readonly long BatchArrays = MemoryBudget.ArrayBytes<LatticeEntityType?>(2);

    [Fact]
    public async Task Each_reservation_needs_exactly_its_bytes_and_a_cancelled_request_funds_the_next_while_sending_is_blocked()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await using var link = HeldChildLink.Start(master.ListenUri!);
        long? atRefusal = null;
        EngineDatabase? node = null;
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(link.Address),
            new EngineTestInputs
            {
                DisableBackgroundMaintenance = true,
                BeforeChildMemoryRefusalDecision = () => atRefusal = node!.Budget.Charged,
            });
        node = child;
        var pieces = child.Set<PieceSchema.Piece>();
        await link.HoldOnceAcknowledgedAsync();
        var taken = pieces.InsertAsync(PieceSchema.Of(1, name: 8, data: 32 * 1024 * 1024)).AsTask();
        await link.HeldAsync();
        var budget = child.Budget;
        var baseline = budget.Charged;
        var single = UnitEstimate(1) + Commands;
        var batch = BatchInputCharge.PerBuilderBytes + UnitEstimate(2) + Commands;

        foreach (var extra in new[] { -1, 0, 1 })
        {
            await ProbeAsync(single + extra, inBatch: false);
            await ProbeAsync(single + SingleBody + extra, inBatch: false);
            await ProbeAsync(batch + BatchBody + BatchArrays + extra, inBatch: true);
        }

        Assert.False(taken.IsCompleted);
        link.Release();
        await ApplicationWait.WithCaptureAsync(taken.WaitAsync(Bound), child);
        Assert.Equal(8, master.Set<PieceSchema.Piece>().Get(1L)?.Name.Length);

        async Task ProbeAsync(long room, bool inBatch)
        {
            var input = inBatch ? batch : single;
            var total = input + (inBatch ? BatchBody + BatchArrays : SingleBody);
            var held = budget.Limit - baseline - room;
            budget.Reserve(held);
            try
            {
                var before = baseline + held;
                Assert.Equal(before, budget.Charged);
                atRefusal = null;
                using var cancellation = new CancellationTokenSource();
                var update = pieces.CreateUpdate(1L);
                update.Assign("Name", new string('u', Name));
                Task writing;
                if (inBatch)
                {
                    var writes = child.CreateWriteBatch();
                    writes.Update(update);
                    writes.Delete<PieceSchema.Piece, long>(2L);
                    Assert.Equal(before + input, budget.Charged);
                    writing = writes.CommitAsync(cancellation.Token).AsTask();
                }
                else
                {
                    writing = update.CommitAsync(cancellation.Token).AsTask();
                }

                if (room < total)
                {
                    await RefusedAsync(writing, LatticeLimitEnum.Memory);
                    Assert.Equal(before + (room < input ? 0 : input), atRefusal);
                }
                else
                {
                    Assert.Null(atRefusal);
                    Assert.False(writing.IsCompleted);
                    Assert.Equal(before + total, budget.Charged);
                    await cancellation.CancelAsync();
                    var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.WaitAsync(Bound));
                    Assert.Equal(cancellation.Token, cancelled.CancellationToken);
                }

                Assert.Equal(before, budget.Charged);
            }
            finally
            {
                budget.Release(held);
            }

            Assert.Equal(baseline, budget.Charged);
        }
    }
}
