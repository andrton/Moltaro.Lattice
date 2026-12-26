using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns.Breaker;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The memory of a load goes only when nobody can reach it any more, and goes whole before anything of the next one is
// there: never two loads at once.
public sealed class EndOfALoadTests
{
    // The read is suspended where it has taken the table of its set and has not entered the protection of reads: nothing
    // tells the reload that it is there. It goes on at each moment of the reload, or when all of it is over.
    [Theory]
    [InlineData(ReloadMomentEnum.Marked)]
    [InlineData(ReloadMomentEnum.Swept)]
    [InlineData(ReloadMomentEnum.Freed)]
    [InlineData(ReloadMomentEnum.Loading)]
    [InlineData(ReloadMomentEnum.CaughtUp)]
    [InlineData(ReloadMomentEnum.Published)]
    [InlineData(ReloadMomentEnum.Back)]
    public async Task A_read_suspended_between_the_table_and_the_protection_never_reads_the_old_load_wherever_it_goes_on(int moment)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        using var suspended = await SuspendedReads.StartAsync(nodes.Child, new EntryReads(nodes.Child), EntryReads.Kinds);

        if ((ReloadMomentEnum)moment == ReloadMomentEnum.Back)
        {
            await nodes.LoseTooMuchAsync();
            await nodes.ReloadedAsync();
            suspended.Release();
        }
        else
        {
            using var held = await nodes.ReloadUntilAsync((ReloadMomentEnum)moment);
            suspended.Release();

            // Nothing is returned while the child has no load to read.
            await nodes.OtherWorkAsync();
            Assert.DoesNotContain(suspended.Reads.Values, read => read.IsCompletedSuccessfully);
            held.Release();
        }

        await suspended.ExpectTheNewLoadOrNoneAsync(round: 2);
        await nodes.ReloadedAsync();
    }

    // A read that is still inside keeps the reload in the middle of its sweep: the slots of the protection that nobody held
    // are taken by then, and the last one is not.
    [Fact]
    public async Task A_read_that_goes_on_while_the_reload_waits_for_another_one_does_not_reach_the_old_load()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var suspended = await SuspendedReads.StartAsync(nodes.Child, reads, EntryReads.Kinds);
        using var inside = new HeldEngineCallback();
        nodes.Child.ArmReadSwitch(_ => inside.Hold());
        var last = reads.Begin("get by class");
        await inside.ReachedAsync(last);

        await nodes.LoseTooMuchAsync();
        await nodes.StepAsync(ReloadStepEnum.Marked);
        await nodes.OtherWorkAsync();
        suspended.Release();
        await nodes.OtherWorkAsync();
        Assert.DoesNotContain(suspended.Reads.Values, read => read.IsCompletedSuccessfully);
        Assert.Equal([ReloadStepEnum.Marked], nodes.Steps);

        inside.Release();
        EntryReads.ExpectRound("get by class", 1, await last.WaitAsync(Bound));
        await suspended.ExpectTheNewLoadOrNoneAsync(round: 2);
        await nodes.ReloadedAsync();
    }

    // A read by key returns what it had begun to read, and so does an enumeration, which is held in its last step. A search,
    // held in its first, finds at the next one that its load has ended.
    [Theory]
    [MemberData(nameof(EntryReads.OfKinds), MemberType = typeof(EntryReads))]
    public async Task The_reload_waits_for_a_read_inside_the_old_load_which_returns_nothing_of_the_new_one(string kind)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        using var inside = new HeldEngineCallback();
        nodes.Child.ArmReadSwitch(_ => inside.Hold());
        var read = new EntryReads(nodes.Child).Begin(kind);
        await inside.ReachedAsync(read);

        await nodes.LoseTooMuchAsync();
        await nodes.StepAsync(ReloadStepEnum.Marked);
        await nodes.OtherWorkAsync();
        Assert.Equal([ReloadStepEnum.Marked], nodes.Steps);
        Assert.False(inside.HasContinued);

        // Only a callback of the application is a reason that somebody has to look for.
        if (!EntryReads.IsView(kind))
        {
            Assert.True(nodes.Says(LatticeDatabaseStateEnum.Loading, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None),
                $"The child whose reload waits for a read is {nodes.Describe()}.");
        }

        inside.Release();

        if (EntryReads.SingleKinds.Contains(kind) || kind.StartsWith("enumerate", StringComparison.Ordinal))
        {
            EntryReads.ExpectRound(kind, 1, await read.WaitAsync(Bound));
        }
        else
        {
            var failure = await Assert.ThrowsAsync<LatticeException>(() => read.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.Unavailable, failure.Error);
        }

        await nodes.ReloadedAsync();
    }

    // The turn has begun and has not taken the lock of the writes: it would find memory that has gone. The new load has
    // turns of its own.
    [Fact]
    public async Task The_reload_waits_for_a_turn_of_the_maintenance_that_has_begun_and_the_maintenance_goes_on_after_it()
    {
        HeldEngineCallback? next = null;
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            BeforeMaintenanceWrites = () => Interlocked.Exchange(ref next, null)?.Hold(),
        });
        using var turn = new HeldEngineCallback();
        Volatile.Write(ref next, turn);
        await turn.ReachedAsync();

        await nodes.LoseTooMuchAsync();
        await nodes.StepAsync(ReloadStepEnum.Marked);
        await nodes.OtherWorkAsync();
        Assert.Equal([ReloadStepEnum.Marked], nodes.Steps);
        Assert.False(turn.HasContinued);

        turn.Release();
        await nodes.ReloadedAsync();
        Assert.Equal(LatticeMaintenanceFailureEnum.None, nodes.Child.GetLocalStatus().MaintenanceFailure);

        using var later = new HeldEngineCallback();
        Volatile.Write(ref next, later);
        await later.ReachedAsync();
    }

    // The allocator of the child counts what it holds of the system. The old load holds all of it until every read has left,
    // and nothing is left of it when the first memory of the new one is asked for.
    [Fact]
    public async Task The_memory_of_the_old_load_is_there_until_the_reads_have_left_and_all_gone_before_the_new_one_takes_any()
    {
        var memory = new CountingNativeAllocator();
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Allocator = memory });
        var before = memory.OutstandingBytes;
        var obtained = memory.Obtained;
        Assert.True(before > 0);

        using var swept = nodes.HoldAt(ReloadMomentEnum.Swept);
        using var freed = await HeldAtFreedAsync();
        Assert.Equal((0, 0L), (memory.Outstanding, memory.OutstandingBytes));
        Assert.Equal(obtained, memory.Obtained);

        freed.Release();
        await nodes.ReloadedAsync();
        Assert.True(memory.Obtained > obtained);

        async Task<HeldEngineCallback> HeldAtFreedAsync()
        {
            var held = nodes.HoldAt(ReloadMomentEnum.Freed);
            await nodes.LoseTooMuchAsync();
            await nodes.ReachedAsync(ReloadMomentEnum.Swept, swept);
            Assert.Equal(before, memory.OutstandingBytes);
            swept.Release();
            await nodes.ReachedAsync(ReloadMomentEnum.Freed, held);
            return held;
        }
    }

    // Its arrays, its connection and what was made for them, which only the collector frees.
    [Fact]
    public async Task Nothing_managed_of_the_old_load_is_held_while_the_new_one_loads()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var ended = LoadProbe.WithoutItsTables(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);

        // Sooner than the hold ends by its own bound.
        ConnectionProbe.ExpectCollected(ended, Bound / 2);

        held.Release();
        await nodes.ReloadedAsync();
    }
}
