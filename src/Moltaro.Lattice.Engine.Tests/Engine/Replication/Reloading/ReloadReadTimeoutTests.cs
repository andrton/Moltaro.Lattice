using System.Diagnostics;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// How long a read waits while its child loads the database again: once for each call, for the ReloadReadTimeout, on a clock
// that only the test moves (LatticeDatabaseOptions.ReloadReadTimeout).
public sealed class ReloadReadTimeoutTests
{
    // The pool adds two threads a second for blocked ones it only notices, so it would need longer than the bound for these.
    private const int PoolThreads = 200;

    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().ReloadReadTimeout;

    private static readonly TimeSpan BeforeTheLoss = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task Reads_of_every_kind_end_with_Unavailable_when_the_ReloadReadTimeout_is_up_and_not_a_tick_before()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var waiting = EntryReads.Kinds.Select(reads.Begin).ToArray();
        await nodes.WaitingAsync(waiting, Timeout);

        nodes.PassReadTime(Timeout - Tick);
        ReloadingNodes.ExpectWaiting(waiting);
        nodes.PassReadTime(Tick);
        foreach (var read in waiting)
        {
            await ErrorAsync(read, LatticeErrorEnum.Unavailable);
        }

        // The reload goes on, and the next read has a wait of its own.
        var next = reads.Begin("get by class");
        await nodes.WaitingAsync([next], Timeout);
        held.Release();
        EntryReads.ExpectRound("get by class", 2, await next.WaitAsync(Bound));
        await nodes.ReloadedAsync();
    }

    // What a node behind a load balancer wants. Before the reload and after it the option changes nothing.
    [Fact]
    public async Task With_a_ReloadReadTimeout_of_zero_reads_are_refused_at_once_during_a_reload_and_at_no_other_time()
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { ReloadReadTimeout = TimeSpan.Zero });
        var reads = new EntryReads(nodes.Child);
        using var asking = nodes.HoldAt(ReloadMomentEnum.Asking);
        using var held = nodes.HoldAt(ReloadMomentEnum.Loading);
        await nodes.LoseTooMuchAsync();
        await nodes.ReachedAsync(ReloadMomentEnum.Asking, asking);
        await reads.ExpectRoundAsync(1);

        asking.Release();
        await nodes.ReachedAsync(ReloadMomentEnum.Loading, held);
        foreach (var kind in EntryReads.Kinds)
        {
            await ErrorAsync(reads.Begin(kind), LatticeErrorEnum.Unavailable);
        }

        Assert.Equal(0, nodes.ReadTime.LiveTimers);
        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
    }

    // The least a timer counts is a millisecond.
    [Fact]
    public async Task The_smallest_ReloadReadTimeout_ends_a_read_and_not_the_reload()
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { ReloadReadTimeout = Tick });
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);

        var read = reads.Begin("view by class");
        var least = TimeSpan.FromMilliseconds(1);
        await nodes.ReadTime.AdvanceOnceArmedAsync(least, least);
        await ErrorAsync(read, LatticeErrorEnum.Unavailable);

        held.Release();
        await nodes.ReloadedAsync();
    }

    [Fact]
    public async Task The_largest_ReloadReadTimeout_is_waited_for_whole_and_a_reload_that_ends_in_time_wakes_the_read()
    {
        var day = TimeSpan.FromDays(1);
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { ReloadReadTimeout = day });
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);

        var read = reads.Begin("get by name");
        await nodes.WaitingAsync([read], day);
        nodes.PassReadTime(day - Tick);
        ReloadingNodes.ExpectWaiting([read]);
        held.Release();
        EntryReads.ExpectRound("get by name", 2, await read.WaitAsync(Bound));
        await nodes.ReloadedAsync();
    }

    // The read is woken by the first reload and suspended before it can enter the protection of the new load, until the
    // second reload stands: it waits again, for what is left of its time.
    [Theory]
    [InlineData("get by class")]
    [InlineData("view by name")]
    public async Task The_wait_of_a_read_begins_once_and_a_second_reload_does_not_renew_it(string kind)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var published = nodes.HoldAt(ReloadMomentEnum.Published);
        using var first = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var read = reads.Begin(kind);
        await nodes.WaitingAsync([read], Timeout);
        nodes.PassReadTime(BeforeTheLoss);

        first.Release();
        await nodes.ReachedAsync(ReloadMomentEnum.Published, published);
        using var suspended = new HeldEngineCallback();
        using (new HeldSlots(nodes.Child))
        {
            nodes.Child.ArmSlotSwitch(suspended.Hold);
            published.Release();
            await suspended.ReachedAsync(read);
        }

        await nodes.ReloadedAsync();
        await nodes.NoTimersOfReadsAsync();
        using var second = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        suspended.Release();
        await nodes.WaitingAsync([read], Timeout - BeforeTheLoss);
        nodes.PassReadTime(Timeout - BeforeTheLoss - Tick);
        ReloadingNodes.ExpectWaiting([read]);
        nodes.PassReadTime(Tick);
        await ErrorAsync(read, LatticeErrorEnum.Unavailable);

        second.Release();
        await nodes.ReloadedAsync(2);
    }

    // Each load that was under way is lost with its connection, and the next one begins anew. The read ends when its time is
    // up once, however many of them failed meanwhile.
    [Fact]
    public async Task A_child_that_loses_its_master_again_and_again_while_it_reloads_does_not_renew_the_wait_of_a_read()
    {
        const int losses = 3;
        var untilTheLoss = Timeout / (losses + 1);
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var read = reads.Begin("get by class");
        var left = Timeout;
        for (var loss = 1; loss <= losses; loss++)
        {
            await nodes.WaitingAsync([read], left);
            nodes.PassReadTime(untilTheLoss);
            left -= untilTheLoss;

            var next = nodes.HoldAt(ReloadMomentEnum.Loading);
            nodes.Link.Cut();
            await nodes.ReachedAsync(ReloadMomentEnum.Loading, next);
            held.Dispose();
            held = next;
        }

        await nodes.WaitingAsync([read], left);
        nodes.PassReadTime(left - Tick);
        ReloadingNodes.ExpectWaiting([read]);
        nodes.PassReadTime(Tick);
        await ErrorAsync(read, LatticeErrorEnum.Unavailable);
        held.Release();
        await nodes.ReloadedAsync();
    }

    // The reads that have a time limit begin during the reload, and a day of the clock of that limit passes while they wait.
    [Fact]
    public async Task The_wait_for_a_reload_does_not_count_into_the_ReadTimeLimit()
    {
        var now = 0L;
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            ReadTimeLimit = TimeSpan.FromSeconds(1),
            ReadTimestamps = () => Volatile.Read(ref now),
        });
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var waiting = EntryReads.Kinds.Except(EntryReads.SingleKinds).ToDictionary(kind => kind, reads.Begin);
        await nodes.WaitingAsync(waiting.Values, Timeout);

        Volatile.Write(ref now, Stopwatch.Frequency * (long)TimeSpan.FromDays(1).TotalSeconds);
        held.Release();
        foreach (var (kind, read) in waiting)
        {
            EntryReads.ExpectRound(kind, 2, await read.WaitAsync(Bound));
        }

        await nodes.ReloadedAsync();
    }

    [Fact]
    public async Task Two_hundred_threads_of_the_pool_that_wait_in_a_read_do_not_hold_the_reload_they_wait_for() =>
        await TestApplication.RunAloneAsync(
            $"{typeof(ReloadReadTimeoutTests).FullName}.{nameof(Two_hundred_threads_of_the_pool_wait_in_a_read_and_the_reload_goes_on_where_nothing_else_runs)}", cases: 1,
            environment: TestApplication.PoolThatMakesUpFor(PoolThreads));

    // The reload needs threads of the pool the reads block. The pool makes up for a thread that is blocked in the wait for a
    // task, here at once, and has to notice one that is blocked in any other wait.
    [Fact(Explicit = true)]
    public async Task Two_hundred_threads_of_the_pool_wait_in_a_read_and_the_reload_goes_on_where_nothing_else_runs()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var waiting = Enumerable.Range(0, PoolThreads).Select(_ => Task.Run(() => reads.Read("get by class"))).ToArray();
        await nodes.WaitingAsync(waiting, Timeout);

        held.Release();
        await nodes.ReloadedAsync();
        Assert.All(await Task.WhenAll(waiting).WaitAsync(Bound), read => Assert.Equal([2], read));
    }
}
