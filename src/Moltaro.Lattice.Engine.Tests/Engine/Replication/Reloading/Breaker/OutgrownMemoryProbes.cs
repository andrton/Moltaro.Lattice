using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "a child whose database has outgrown its memory stops and says so, and does not serve old data for ever".
// The child is Ready and its memory is full when its master gives it up, so the reload itself begins without any to spare.
public sealed class OutgrownMemoryProbes
{
    private const int Segment = 64 * 1024;

    private const long Limit = 4 * 1024 * 1024;

    // The memory of the child fills up a change at a time, so that nothing is left of it when the first change waits.
    [Fact]
    public async Task A_child_that_was_filled_to_the_last_segment_is_Faulted_for_Memory()
    {
        await using var nodes = await OpenAsync();

        await FillAsync(nodes, lose: false);

        await Eventually.HoldsAsync(() => nodes.Child.GetLocalStatus() is { State: LatticeDatabaseStateEnum.Faulted, Reason: LatticeStatusReasonEnum.Memory },
            () => $"The child is not Faulted for its memory: {Returning.Describe(nodes.Child)}, after {nodes.Link.Attempts} attempts.");
        await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);
    }

    // The database fits again before the child asks for it.
    [Fact]
    public async Task A_child_that_was_filled_to_the_last_segment_loads_the_database_once_it_fits_again()
    {
        await using var nodes = await OpenAsync();
        await FillAsync(nodes, lose: true);

        var batch = nodes.Master.CreateWriteBatch();
        foreach (var entry in nodes.Master.Set<ReloadSchema.Entry>().Enumerate().Where(entry => entry.Id > ReloadSchema.Entries))
        {
            batch.Delete<ReloadSchema.Entry, long>(entry.Id);
        }

        await batch.CommitAsync().AsTask().WaitAsync(Bound);
        var written = await ReloadSchema.WriteRoundAsync(nodes.Master, 9);
        nodes.Link.Refusing = false;

        await Returning.FollowsAtAsync(nodes.Child, written);
        await new EntryReads(nodes.Child).ExpectRoundAsync(9);
    }

    // Changes of a quarter of a segment, until the first of them waits for memory, and some more that follow it. The master
    // then gives the child up, or the child loses it at once. Until then each comes once the child has confirmed the one
    // before it: its master would give up a child that is only slow, and its database would still fit.
    private static async Task FillAsync(ReturningNodes nodes, bool lose)
    {
        var next = ReloadSchema.Entries;
        await Eventually.HoldsAsync(() =>
        {
            if (nodes.Child.GetLocalStatus().Reason == LatticeStatusReasonEnum.Memory)
            {
                return true;
            }

            if (nodes.Master.Counters.PendingDeliveryBytes == 0)
            {
                nodes.Master.Set<ReloadSchema.Entry>().InsertAsync(ReloadSchema.EntryOf(++next, 1, Segment / 4)).AsTask().GetAwaiter().GetResult();
            }

            return false;
        }, () => $"The memory of the child is not full: {Returning.Describe(nodes.Child)}.");
        if (lose)
        {
            nodes.Link.Cut(refusing: true);
        }

        for (var more = 0; more < 20; more++)
        {
            await nodes.Master.Set<ReloadSchema.Entry>().InsertAsync(ReloadSchema.EntryOf(++next, 1, Segment / 4));
        }
    }

    private static Task<OutgrownNodes> OpenAsync() => OutgrownNodes.OpenAsync(new ArenaOptions { MemoryLimit = Limit, SegmentSize = Segment });
}
