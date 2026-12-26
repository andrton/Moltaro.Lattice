using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Memory;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A reload needs the memory of one load and never of two. One that its memory refuses is tried once more, and the child
// then stops: it has too little memory for its database.
public sealed class ReloadMemoryTests
{
    // Forty of them make a load of over five MiB, beside less than one MiB of everything else.
    private const int Data = 128 * 1024;

    private const int Segment = 64 * 1024;

    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().ReloadReadTimeout;

    [Fact]
    public async Task A_child_reloads_within_a_memory_limit_that_would_not_hold_two_loads()
    {
        var (limit, _) = await MeasureAsync();
        await using var nodes = await OpenAsync(new CountingNativeAllocator(), limit);

        for (var reload = 1; reload <= 3; reload++)
        {
            await nodes.LoseTooMuchAsync();
            await nodes.ReloadedAsync(reload);
        }

        Assert.Equal(0, nodes.StepsAt(ReloadStepEnum.Refused));
    }

    // The limit of the child, or the system, refuses the memory in the middle of the load. What came of the load has gone
    // before the next attempt, which finds the memory it needs. A later reload that is refused has two attempts again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reload_whose_memory_is_refused_once_is_tried_again_and_the_child_becomes_Ready(bool bySystem)
    {
        var (limit, load) = await MeasureAsync();
        var memory = new CountingNativeAllocator();
        IDisposable? taken = null;
        var outstanding = new List<long>();
        await using var nodes = await OpenAsync(memory, limit, refused: () =>
        {
            outstanding.Add(memory.OutstandingBytes);
            taken?.Dispose();
        });
        var reads = new EntryReads(nodes.Child);

        for (var reload = 1; reload <= 2; reload++)
        {
            using var freed = await nodes.ReloadUntilAsync(ReloadMomentEnum.Freed);
            var reading = reads.Begin("get by class");
            await nodes.WaitingAsync([reading], Timeout);
            taken = Refuse(nodes.Child, memory, bySystem, load);
            freed.Release();

            await nodes.ReloadedAsync(reload);
            Assert.Equal(reload, nodes.StepsAt(ReloadStepEnum.Refused));
            EntryReads.ExpectRound("get by class", nodes.Round, await reading.WaitAsync(Bound));
        }

        Assert.Equal([0, 0], outstanding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_whose_reload_is_refused_memory_twice_is_Faulted_for_Memory_refuses_everything_at_once_and_tries_nothing_again(bool bySystem)
    {
        var (limit, load) = await MeasureAsync();
        var memory = new CountingNativeAllocator();
        var refusedAgain = () => { };
        var setup = Setup(memory, limit, () => refusedAgain());
        await using var nodes = await ReloadingNodes.OpenAsync(setup);
        var child = nodes.Child;
        var seen = child.Position;
        var reads = new EntryReads(child);
        using var begun = reads.Start("enumerate by class");
        Assert.True(begun.MoveNext());
        var applying = child.WaitForPositionAsync(Returning.Ahead(seen, 1), ReplicationNodes.BeyondTheBound).AsTask();
        using var freed = await nodes.ReloadUntilAsync(ReloadMomentEnum.Freed);
        var reading = reads.Begin("get by class");
        await nodes.WaitingAsync([reading], Timeout);

        using var taken = Refuse(child, memory, bySystem, load);
        refusedAgain = () =>
        {
            if (bySystem)
            {
                Refuse(child, memory, bySystem, load);
            }
        };
        freed.Release();
        await nodes.UntilAsync(() => child.State == LatticeDatabaseStateEnum.Faulted, () => $"The child is not Faulted: {nodes.Describe()}.");

        // The clocks of these waits stand still, so the fault ended them.
        await ErrorAsync(reading, LatticeErrorEnum.Unavailable);
        await ErrorAsync(applying, LatticeErrorEnum.Unavailable);
        await ExpectStoppedAsync();
        var attempts = nodes.Link.Attempts;

        // Memory that comes back changes nothing: somebody has to give the child more, close it and open it again.
        taken?.Dispose();
        memory.FailAt = 0;
        await nodes.OtherWorkAsync();
        await ExpectStoppedAsync();
        Assert.Equal(attempts, nodes.Link.Attempts);
        Assert.Equal((1, 0), (nodes.StepsAt(ReloadStepEnum.Refused), nodes.StepsAt(ReloadStepEnum.Published)));
        await child.CloseAsync().AsTask().WaitAsync(Bound);
        memory.ExpectEverythingReturned();

        async Task ExpectStoppedAsync()
        {
            await Eventually.HoldsAsync(() => setup.Time.LiveTimers == 0, () => $"The faulted child waits for something: {setup.Time.LiveTimers} timers.");
            var status = child.GetLocalStatus();
            Assert.Equal((LatticeDatabaseStateEnum.Faulted, LatticeConnectionStateEnum.Disconnected, LatticeStatusReasonEnum.Memory), (status.State, status.Connection, status.Reason));
            foreach (var kind in EntryReads.Kinds)
            {
                await ErrorAsync(reads.Begin(kind), LatticeErrorEnum.Unavailable);
            }

            await EntryReads.ExpectEndedAsync("enumerate by class", begun);
            await ErrorAsync(ReloadSchema.WriteNoteAsync(child, 1), LatticeErrorEnum.Unavailable);
            await ErrorAsync(child.Locks.AcquireExclusiveAsync(Team).AsTask(), LatticeErrorEnum.Unavailable);
            await ErrorAsync(child.WaitForPositionAsync(seen, ReplicationNodes.BeyondTheBound).AsTask(), LatticeErrorEnum.Unavailable);
            Assert.Equal((0, 0), (nodes.ReadTime.LiveTimers, nodes.PositionTime.LiveTimers));
        }
    }

    // Half of a load fits, as in an instance whose memory something else has taken, or the system fails the third request
    // for a segment. The child stands before its first request for the new load.
    private static IDisposable? Refuse(EngineDatabase child, CountingNativeAllocator memory, bool bySystem, long load)
    {
        if (bySystem)
        {
            memory.FailAt = memory.Requests + 3;
            return null;
        }

        var length = child.Budget.Limit - child.Budget.Charged - (load / 2) - RuntimeLayout.ArrayHeaderBytes;
        return child.HoldBudgetBacking(checked((int)length));
    }

    // A limit that leaves half of a load beside the most that one load needed, and the native bytes of the load.
    private static async Task<(long Limit, long Load)> MeasureAsync()
    {
        var memory = new CountingNativeAllocator();
        await using var nodes = await OpenAsync(memory, limit: 64 * 1024 * 1024);
        var load = memory.OutstandingBytes;
        var limit = nodes.Child.Budget.Peak + (load / 2);
        Assert.True(limit < 2 * load, $"The limit {limit} holds two loads of {load}.");
        return (limit, load);
    }

    private static Task<ReloadingNodes> OpenAsync(CountingNativeAllocator memory, long limit, Action? refused = null) =>
        ReloadingNodes.OpenAsync(Setup(memory, limit, refused));

    private static ReloadSetup Setup(CountingNativeAllocator memory, long limit, Action? refused) => new()
    {
        Data = Data,
        Allocator = memory,
        Arena = new ArenaOptions { MemoryLimit = limit, SegmentSize = Segment },
        Refused = refused,
    };
}
