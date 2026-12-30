using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding.Memory;

// A forwarded write in its resolution waits for the writes admitted before it and holds back the preparation of
// the later writes of its child (docs/decisions/write-admission.md, "Master writes under memory pressure"). A
// replace made on the master is held in the persistence step of the test (HeldPersistence) with its estimate;
// the memory of the master is then held when the forwarded insert arrives, leaving less than its estimate and
// enough beside the estimate of the replace. A later insert of the same child is admitted and waits.
public sealed class ResolutionOrderTests
{
    // Less than the estimate of an insert, and with the estimate the replace releases at its publication more.
    private const long Room = 2_048;

    [Fact]
    public async Task A_forwarded_write_in_resolution_waits_for_a_write_admitted_before_it_and_defers_a_later_write_of_its_child()
    {
        var storage = new HeldPersistence(holding: false);
        await using var nodes = await ForwardingNodes.OpenAsync(persistence: storage);

        try
        {
            await nodes.StoreAsync(1);
            storage.Hold();
            var earlier = nodes.Master.Set<PieceSchema.Piece>().ReplaceAsync(PieceSchema.Of(1, 9)).AsTask();
            await storage.NextAsync();
            var pieces = nodes.Child.Set<PieceSchema.Piece>();
            var results = new LatticeWriteResult[3];

            using (nodes.LeaveAtNextRequestFrame(Room))
            {
                var waits = RefusedWriteWait.Begins(nodes.Master);
                var forwarded = pieces.InsertAsync(PieceSchema.Of(2, 8)).AsTask();
                await RefusedWriteWait.ExpectWaitingAsync(waits, forwarded);

                var later = pieces.InsertAsync(PieceSchema.Of(3, 8)).AsTask();
                await Eventually.HoldsAsync(() => nodes.Master.Counters.QueuedWrites == 3,
                    "The later write of the child was not admitted beside the replace and the write in resolution.");
                Assert.False(forwarded.IsCompleted);
                Assert.False(later.IsCompleted);

                storage.ReleaseAll();
                results[0] = await earlier.WaitAsync(Bound);
                results[1] = await forwarded.WaitAsync(Bound);
                results[2] = await later.WaitAsync(Bound);
            }

            Assert.All(results, result => Assert.True(result.Changed));
            var sequences = results.Select(result => PositionSequence.Of(result.Position)).ToArray();
            Assert.Equal(sequences.Order(), sequences);
            Assert.Equal(sequences.Distinct(), sequences);
            Assert.Equal(0, nodes.Master.Counters.QueuedWrites);
            await Settled.WaitAsync(nodes.Master, nodes.Child);
            ExpectAtRest(nodes.Master, nodes.Allocator);
        }
        finally
        {
            storage.ReleaseAll();
        }
    }
}
