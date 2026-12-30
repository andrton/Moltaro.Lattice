using System.Collections.Concurrent;
using System.Diagnostics;
using Moltaro.Lattice.TestSupport.Diagnostics;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// How long the reads of a child wait while it loads the database again: until the ReloadReadTimeout has passed since the
// child stopped serving its old data, whenever a read began (LatticeDatabaseOptions.ReloadReadTimeout). Only the test moves
// that clock.
public sealed class ReloadReadTimeoutTests
{
    // Many more than the processors of a machine, for each of which the pool has a thread by itself.
    private const int PoolThreads = 200;

    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().ReloadReadTimeout;

    // Those that began with the reload, and those that began a tick before its time was up.
    [Fact]
    public async Task Reads_of_every_kind_wait_until_the_ReloadReadTimeout_is_up_and_not_a_tick_less_and_later_ones_are_refused_at_once()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var early = EntryReads.Kinds.Select(reads.Begin).ToArray();
        await nodes.WaitingAsync(early);
        nodes.PassReadTime(Timeout - Tick);
        var late = EntryReads.Kinds.Select(reads.Begin).ToArray();
        await nodes.WaitingAsync([.. early, .. late]);

        nodes.PassReadTime(Tick);
        await ReloadingNodes.ExpectRefusedAsync([.. early, .. late]);

        // At that moment, and long after it.
        await ReloadingNodes.ExpectRefusedAsync([.. EntryReads.Kinds.Select(reads.Begin)]);
        nodes.PassReadTime(TimeSpan.FromDays(1));
        await ReloadingNodes.ExpectRefusedAsync([.. EntryReads.Kinds.Select(reads.Begin)]);

        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
    }

    // The other tests take two looks at the clock for a wait (ReadingThread.WaitingAsync), which a read that spins makes as
    // well. A wait of a millisecond can end early, but only once in a step of the clock of the system, half a millisecond at
    // the finest, so that these take 10 ms or more; a read that spins needs some microseconds for as many looks.
    [Fact]
    public async Task A_read_whose_time_is_nearly_up_waits_between_its_looks_at_the_clock_and_does_not_spin()
    {
        const int waits = 20;
        var least = TimeSpan.FromMilliseconds(5);
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        nodes.PassReadTime(Timeout - Tick);

        // Noted by the read itself: the time until the test sees them would hide that they came at once.
        var looks = new ConcurrentQueue<long>();
        nodes.ReadTime.BeforeNextTimestamp(NoteLook);
        var read = reads.Begin("get by class");
        await Eventually.HoldsAsync(() => looks.Count > waits || read.IsCompleted, () => $"The read looked {looks.Count} times at its clock, not {waits + 1}.", Bound / 2);
        ReadingThread.ExpectWaiting([read]);
        var took = Stopwatch.GetElapsedTime(looks.First(), looks.Last());
        Assert.True(took >= least, $"The read spins until its time is up: it looked {waits + 1} times at its clock in {took.TotalMilliseconds} ms.");

        nodes.PassReadTime(Tick);
        await ReloadingNodes.ExpectRefusedAsync([read]);
        held.Release();
        await nodes.ReloadedAsync();

        void NoteLook()
        {
            looks.Enqueue(Stopwatch.GetTimestamp());
            if (looks.Count <= waits)
            {
                nodes.ReadTime.BeforeNextTimestamp(NoteLook);
            }
        }
    }

    [Fact]
    public async Task A_read_that_comes_once_the_time_is_up_is_refused_at_once_also_when_no_read_waited_before_it()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);

        nodes.PassReadTime(Timeout);
        await ReloadingNodes.ExpectRefusedAsync([.. EntryReads.Kinds.Select(reads.Begin)]);

        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
    }

    // The thread of the read stands at its look at the clock, on either side of it, while the reload ends in time and the
    // clock then moves past the time of the reload.
    [Theory]
    [InlineData("get by class", true)]
    [InlineData("get by class", false)]
    [InlineData("find by a range by name", true)]
    [InlineData("view by class", false)]
    public async Task A_read_that_came_in_time_is_answered_when_the_reload_ended_in_time_however_late_its_thread_goes_on(string kind, bool beforeTheClock)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        using var looking = new HeldEngineCallback();
        if (beforeTheClock)
        {
            nodes.ReadTime.BeforeNextTimestamp(looking.Hold);
        }
        else
        {
            nodes.ReadTime.OnNextTimestamp(looking.Hold);
        }

        var read = reads.Begin(kind);
        await looking.ReachedAsync(read);
        nodes.PassReadTime(Timeout - Tick);
        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);

        nodes.PassReadTime(Timeout);
        looking.Release();
        EntryReads.ExpectRound(kind, 2, await read.WaitAsync(Bound));
    }

    // Until the first of the new data comes, the child serves what it has, however long that takes.
    [Fact]
    public async Task The_time_counts_from_the_moment_the_child_stops_serving_its_old_data()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var marked = nodes.HoldAt(ReloadMomentEnum.Marked);
        using var loading = nodes.HoldAt(ReloadMomentEnum.Loading);
        using (var accepted = await nodes.ReloadUntilAsync(ReloadMomentEnum.Accepted))
        {
            nodes.PassReadTime(Timeout);
            await reads.ExpectRoundAsync(1);
            accepted.Release();
        }

        await nodes.ReachedAsync(ReloadMomentEnum.Marked, marked);
        nodes.PassReadTime(Timeout / 2);
        marked.Release();
        await nodes.ReachedAsync(ReloadMomentEnum.Loading, loading);

        // It begins with the half of the time that is left.
        var read = reads.Begin("get by class");
        await nodes.WaitingAsync([read]);
        nodes.PassReadTime((Timeout / 2) - Tick);
        ReadingThread.ExpectWaiting([read]);
        nodes.PassReadTime(Tick);
        await ReloadingNodes.ExpectRefusedAsync([read]);

        loading.Release();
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
        await ReloadingNodes.ExpectRefusedAsync([.. EntryReads.Kinds.Select(reads.Begin)]);

        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
    }

    // The least a thread waits is a millisecond.
    [Fact]
    public async Task The_smallest_ReloadReadTimeout_ends_a_read_and_not_the_reload()
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { ReloadReadTimeout = Tick });
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);

        var read = reads.Begin("view by class");
        await nodes.WaitingAsync([read]);
        nodes.PassReadTime(TimeSpan.FromMilliseconds(1));
        await ReloadingNodes.ExpectRefusedAsync([read]);

        held.Release();
        await nodes.ReloadedAsync();
    }

    [Fact]
    public async Task The_largest_ReloadReadTimeout_is_waited_for_whole_and_a_reload_that_ends_in_time_wakes_its_reads()
    {
        var day = TimeSpan.FromDays(1);
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { ReloadReadTimeout = day });
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);

        var early = reads.Begin("get by name");
        await nodes.WaitingAsync([early]);
        nodes.PassReadTime(day - Tick);
        var late = reads.Begin("get by name");
        await nodes.WaitingAsync([early, late]);
        held.Release();
        EntryReads.ExpectRound("get by name", 2, await early.WaitAsync(Bound));
        EntryReads.ExpectRound("get by name", 2, await late.WaitAsync(Bound));
        await nodes.ReloadedAsync();
    }

    // The read is woken by the first reload and suspended before it can enter the protection of the new load, until the
    // second reload stands: it waits again, for as long as any read of the second.
    [Theory]
    [InlineData("get by class")]
    [InlineData("view by name")]
    public async Task Each_reload_has_a_time_of_its_own_also_for_a_read_that_waited_for_the_one_before(string kind)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var published = nodes.HoldAt(ReloadMomentEnum.Published);
        using var first = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var read = reads.Begin(kind);
        await nodes.WaitingAsync([read]);
        nodes.PassReadTime(Timeout / 2);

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
        nodes.PassReadTime(Timeout);
        using var second = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        await nodes.WaitingAfterAsync(suspended, read);
        nodes.PassReadTime(Timeout - Tick);
        ReadingThread.ExpectWaiting([read]);
        nodes.PassReadTime(Tick);
        await ReloadingNodes.ExpectRefusedAsync([read]);

        second.Release();
        await nodes.ReloadedAsync(2);
    }

    // Each load that was under way is lost with its connection, and the next one begins anew. It is one reload, and its time
    // is up once, for the reads of every load.
    [Fact]
    public async Task A_child_that_loses_its_master_again_and_again_while_it_reloads_does_not_renew_the_time_of_its_reload()
    {
        const int losses = 3;
        var part = Timeout / (losses + 1);
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        var waiting = new List<Task> { reads.Begin("get by class") };
        for (var loss = 1; loss <= losses; loss++)
        {
            await nodes.WaitingAsync(waiting);
            nodes.PassReadTime(part);
            await LoseTheLoadAsync();
            waiting.Add(reads.Begin("get by class"));
        }

        await nodes.WaitingAsync(waiting);
        nodes.PassReadTime(part - Tick);
        ReadingThread.ExpectWaiting(waiting);
        nodes.PassReadTime(Tick);
        await ReloadingNodes.ExpectRefusedAsync(waiting);

        // Nor does a loss after it give the reads another time.
        await LoseTheLoadAsync();
        await ReloadingNodes.ExpectRefusedAsync([reads.Begin("get by class")]);
        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);

        async Task LoseTheLoadAsync()
        {
            var next = nodes.HoldAt(ReloadMomentEnum.Loading);
            nodes.Link.Cut();
            await nodes.ReachedAsync(ReloadMomentEnum.Loading, next);
            held.Dispose();
            held = next;
        }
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
        await nodes.WaitingAsync(waiting.Values);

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
            environment: TestApplication.PoolThatAddsForWaitsAlone);

    // The reload needs a thread of the pool, and the reads block every one it has. The pool makes up for a thread that is
    // blocked in the wait for a task, and here for no other: after any other wait the reload would never go on.
    [Fact(Explicit = true)]
    public async Task Two_hundred_threads_of_the_pool_wait_in_a_read_and_the_reload_goes_on_where_nothing_else_runs()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        Assert.True(ThreadPool.SetMinThreads(PoolThreads, 1));

        var answered = await OwnThread.Run(() =>
        {
            var waiting = HoldThePool(reads, PoolThreads, PoolThreads);

            held.Release();
            SpinWait.SpinUntil(() => waiting.All(read => read.IsCompleted), Bound);
            var left = waiting.Count(read => !read.IsCompleted);
            var pool = PoolWatch.Describe();

            // Ends the reads that hold the reload, if any do: the end of the test needs the pool as well.
            nodes.PassReadTime(Timeout);
            Assert.True(left == 0, $"{left} of {waiting.Length} reads hold the reload they wait for: {pool}.");
            return waiting;
        });

        await nodes.ReloadedAsync();
        Assert.All(await Task.WhenAll(answered), read => Assert.Equal([2], read));
    }

    // In a process of its own, whose pool the test may take whole.
    [Fact]
    public async Task Reads_that_hold_every_thread_of_the_pool_are_refused_in_time_and_let_the_reload_go_on() =>
        await TestApplication.RunAloneAsync(
            $"{typeof(ReloadReadTimeoutTests).FullName}.{nameof(Reads_that_hold_every_thread_of_the_pool_are_refused_in_time_and_let_the_reload_go_on_where_nothing_else_runs)}", cases: 1);

    // A container or an application can give the pool a largest size. The reload and every timer need a thread of it, and no
    // read gives one back before it is refused: the time has to end each read without another thread. The test looks on from a
    // thread of its own.
    [Fact(Explicit = true)]
    public async Task Reads_that_hold_every_thread_of_the_pool_are_refused_in_time_and_let_the_reload_go_on_where_nothing_else_runs()
    {
        const int largest = 32;
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var held = await nodes.ReloadUntilAsync(ReloadMomentEnum.Loading);
        ThreadPool.GetMaxThreads(out _, out var ports);
        Assert.True(ThreadPool.SetMinThreads(largest, 1) && ThreadPool.SetMaxThreads(largest, ports));

        var refused = await OwnThread.Run(() =>
        {
            var waiting = HoldThePool(reads, 10 * largest, largest);

            nodes.PassReadTime(Timeout);
            Assert.True(SpinWait.SpinUntil(() => waiting.All(read => read.IsCompleted), Bound / 2),
                $"{waiting.Count(read => !read.IsCompleted)} of {waiting.Length} reads wait for the reload, though its time is up.");
            return waiting;
        });

        await ReloadingNodes.ExpectRefusedAsync(refused);
        held.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
    }

    // Begins the reads on the pool and returns once so many of them hold a thread of it. The pool has to have that many by
    // itself (SetMinThreads), so that they begin side by side: a thread it adds for a read that waits comes only once that
    // read waits, and on a busy machine no bound is long enough for such a chain. Runs on a thread of the test's own.
    private static Task<long[]>[] HoldThePool(EntryReads reads, int count, int threads)
    {
        var waiting = Enumerable.Range(0, count).Select(_ => ReadingThread.Run(() => reads.Read("get by class"), TaskCreationOptions.None)).ToArray();

        // A read seen blocked holds its thread for as long as it has not ended.
        var holding = new HashSet<Task>();
        var allHeld = SpinWait.SpinUntil(() =>
        {
            holding.UnionWith(waiting.Where(ReadingThread.IsBlocked));
            return holding.Count == threads;
        }, Bound / 2);
        Assert.True(allHeld, $"{holding.Count} reads hold a thread of the pool, not {threads}: {PoolWatch.Describe()}.");
        ReadingThread.ExpectWaiting(waiting);
        return waiting;
    }
}
