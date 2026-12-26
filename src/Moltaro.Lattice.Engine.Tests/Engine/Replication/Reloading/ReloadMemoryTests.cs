using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Roots;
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
        await using var nodes = await OpenAsync(memory, limit, () => refusedAgain());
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
            await nodes.NoTimersAsync();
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

    // The attempts are counted over the whole reload, from the end of the old load until the child is Ready: otherwise a
    // child whose connection fails now and then would load a database that it cannot hold again and again.
    [Fact]
    public async Task A_loss_of_the_connection_between_two_refusals_of_memory_does_not_give_a_reload_more_attempts()
    {
        var (limit, load) = await MeasureAsync();
        await using var nodes = await RefusedAndLostAsync(new CountingNativeAllocator(), limit, load);
        using var loading = nodes.HoldAt(ReloadMomentEnum.Loading);
        nodes.Link.Refusing = false;
        await nodes.ReachedAsync(ReloadMomentEnum.Loading, loading);

        using var taken = Refuse(nodes.Child, new CountingNativeAllocator(), bySystem: false, load);
        loading.Release();

        await FaultedForMemoryAsync(nodes);
        Assert.Equal((1, 0), (nodes.StepsAt(ReloadStepEnum.Refused), nodes.StepsAt(ReloadStepEnum.Published)));
    }

    [Fact]
    public async Task A_child_closed_between_a_refusal_of_memory_and_the_next_attempt_ends_as_it_does_at_any_other_moment()
    {
        var (limit, load) = await MeasureAsync();
        var memory = new CountingNativeAllocator();
        await using var nodes = await RefusedAndLostAsync(memory, limit, load);
        var reading = new EntryReads(nodes.Child).Begin("get by class");
        await nodes.WaitingAsync([reading], Timeout);

        await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => reading.WaitAsync(Bound));
        Assert.Equal(LatticeDatabaseStateEnum.Closed, nodes.Child.State);
        memory.ExpectEverythingReturned();
        await nodes.NoTimersAsync();
        Assert.Equal(0, nodes.Child.Budget.Charged);
    }

    // The entities fit, and the change that came while they were sent does not: it writes all of them anew, and the child holds
    // the old ones until it has the new.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refusal_of_memory_while_the_child_catches_up_is_one_of_its_load(bool again)
    {
        var (limit, _) = await MeasureAsync();
        var isLarge = true;
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            Data = Data,
            Arena = new ArenaOptions { MemoryLimit = limit, SegmentSize = Segment },
            DuringEachReload = master => Volatile.Read(ref isLarge) ? ReloadSchema.WriteRoundAsync(master, 2, Data) : Task.CompletedTask,
            Refused = () => Volatile.Write(ref isLarge, again),
        });

        await nodes.LoseTooMuchAsync();
        if (again)
        {
            await FaultedForMemoryAsync(nodes);
        }
        else
        {
            await nodes.ReloadedAsync();
        }

        Assert.Equal((1, again ? 0 : 1), (nodes.StepsAt(ReloadStepEnum.Refused), nodes.StepsAt(ReloadStepEnum.Published)));
    }

    // The slots for entities are memory of another kind, and a child without enough of them ends the same way.
    [Fact]
    public async Task A_child_whose_master_has_more_entities_than_it_has_slots_for_is_Faulted_for_Memory_after_two_attempts()
    {
        const long firstNote = 10_000;
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { RootPageLimit = 1 });
        await nodes.LoseTooMuchAsync(back: false);
        var batch = nodes.Master.CreateWriteBatch();
        for (var note = 0; note < RootTable.EntriesPerPage; note++)
        {
            batch.Insert(new ReloadSchema.Note { Id = firstNote + note });
        }

        await batch.CommitAsync().AsTask().WaitAsync(Bound);
        nodes.Link.Refusing = false;

        await FaultedForMemoryAsync(nodes);
        Assert.Equal((1, 0), (nodes.StepsAt(ReloadStepEnum.Refused), nodes.StepsAt(ReloadStepEnum.Published)));
    }

    private static Task FaultedForMemoryAsync(ReloadingNodes nodes) => nodes.UntilAsync(
        () => nodes.Says(LatticeDatabaseStateEnum.Faulted, LatticeConnectionStateEnum.Disconnected, LatticeStatusReasonEnum.Memory),
        () => $"The child is not Faulted for its memory: {nodes.Describe()}.");

    // Its memory has refused a load once, and it lost its master then, which stays away. The memory is free again.
    private static async Task<ReloadingNodes> RefusedAndLostAsync(CountingNativeAllocator memory, long limit, long load)
    {
        IDisposable? taken = null;
        ReloadingNodes? opened = null;
        opened = await OpenAsync(memory, limit, refused: () =>
        {
            taken!.Dispose();
            opened!.Link.Cut(refusing: true);
        });

        try
        {
            using var freed = await opened.ReloadUntilAsync(ReloadMomentEnum.Freed);
            taken = Refuse(opened.Child, memory, bySystem: false, load);
            freed.Release();
            await opened.StepAsync(ReloadStepEnum.Refused);
            await opened.UntilAsync(() => opened.Says(LatticeDatabaseStateEnum.Connecting, LatticeConnectionStateEnum.Connecting, LatticeStatusReasonEnum.ConnectionLost),
                () => $"The child that lost its master after a refusal of memory is {opened.Describe()}.");
            return opened;
        }
        catch
        {
            await opened.DisposeAsync();
            throw;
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
