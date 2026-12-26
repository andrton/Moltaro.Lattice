using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions;

// The waiters of the clock (docs/design/write-path.md, "Waiting for a published position"): a wait for a
// later position registers its target, and the waiters of one target share it. A publication completes the
// targets it reached, all their waiters at once, and no target above it; a waiter that ends by its timeout
// or its token leaves its target, and the other waiters of that target stay. A child that comes back under
// another line of leaderships decides every wait again. Every wait of these tests has a timeout of an hour,
// far beyond the bound of the test, so a wait that ends within the bound did not end by its time.
public sealed class PositionClockWaitersTests
{
    private const ulong History = 0x0FED_CBA9_8765_4321;

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static readonly LeadershipLine Before = LeadershipLine.TryCreate([new LatticePersistenceLeadership(1, 0)])!;

    [Fact]
    public async Task One_publication_completes_every_waiter_of_its_target()
    {
        var clock = new PositionClock(History, ReadyLifecycle.Of(this));
        var waits = Enumerable.Range(0, 3).Select(_ => clock.WaitAsync(clock.At(2), Hour, CancellationToken.None).AsTask()).ToList();

        clock.Publish(2);
        clock.Wake();

        await Task.WhenAll(waits).WaitAsync(Bound);
    }

    [Fact]
    public async Task Waiter_that_times_out_or_is_cancelled_leaves_and_another_waiter_of_its_target_stays_until_a_publication_reaches_it()
    {
        var clock = new PositionClock(History, ReadyLifecycle.Of(this));
        using var cancellation = new CancellationTokenSource();
        var staying = clock.WaitAsync(clock.At(2), Hour, CancellationToken.None).AsTask();
        var timingOut = clock.WaitAsync(clock.At(2), TimeSpan.FromMilliseconds(20), CancellationToken.None).AsTask();
        var cancelled = clock.WaitAsync(clock.At(2), Hour, cancellation.Token).AsTask();

        await cancellation.CancelAsync();

        var timedOut = await Assert.ThrowsAsync<LatticeException>(() => timingOut.WaitAsync(Bound));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, timedOut.Error);
        Assert.False(staying.IsCompleted, "The waiter that stayed ended with the others.");

        clock.Publish(2);
        clock.Wake();

        await staying.WaitAsync(Bound);
    }

    [Fact]
    public async Task Publication_completes_the_targets_it_reached_and_not_a_higher_one()
    {
        var clock = new PositionClock(History, ReadyLifecycle.Of(this));
        var lower = clock.WaitAsync(clock.At(2), Hour, CancellationToken.None).AsTask();
        var higher = clock.WaitAsync(clock.At(4), Hour, CancellationToken.None).AsTask();

        clock.Publish(3);
        clock.Wake();

        await lower.WaitAsync(Bound);
        Assert.False(higher.IsCompleted, "A publication completed a target above it.");

        clock.Publish(4);
        clock.Wake();

        await higher.WaitAsync(Bound);
    }

    // The position belongs to both lines. The first wait reads its clock at the gate, and what it runs there comes on the
    // thread that holds the gate: a child comes back under the next line, as far as the gate lets it, and the second wait
    // registers. So this wait begins while the line changes, and before the others are decided again.
    [Fact]
    public async Task Wait_that_begins_while_another_line_of_leaderships_comes_is_reached_by_the_publication_of_its_position()
    {
        var after = LeadershipLine.TryCreate([new LatticePersistenceLeadership(1, 0), new LatticePersistenceLeadership(2, 3)])!;
        var time = new ControlledTime();
        var clock = new PositionClock(History, ReadyLifecycle.Of(this), time) { Leaderships = Before, Follows = true };
        clock.Publish(1);
        using var ending = new CancellationTokenSource();
        var returning = new Thread(() => clock.Continue(after)) { IsBackground = true };
        var stoodAtTheGate = false;
        var second = Task.CompletedTask;

        // The first time a wait reads is that of its beginning, and the next one that it reads at the gate.
        time.OnNextTimestamp(() => time.OnNextTimestamp(() =>
        {
            returning.Start();
            stoodAtTheGate = SpinWait.SpinUntil(() => returning.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), Bound);
            second = clock.WaitAsync(new LatticePosition(History, 1, 3), Hour, ending.Token).AsTask();
        }));
        var first = clock.WaitAsync(new LatticePosition(History, 1, 2), Hour, ending.Token).AsTask();

        try
        {
            Assert.True(stoodAtTheGate, "The new line did not come while the first wait held the gate.");
            Assert.True(returning.Join(Bound));
            clock.Publish(3);
            clock.Wake();
            await first.WaitAsync(Bound);
            await second.WaitAsync(Bound);
        }
        finally
        {
            await ending.CancelAsync();
        }
    }

    // A wait for a position that a failover lost races the return of its child: the line of the new master comes, and then
    // the same sequence under the next leadership. Whichever the wait sees first, it never succeeds. A wrong order of the
    // reads of a wait shows itself rarely, so the test is a guard of that order more than a proof. Each round hands
    // over between two threads of their own (OwnThread), which costs what the scheduler of the machine gives, so the test
    // races for as many rounds as fit a budget of time, at most MostRounds. The barrier decides between two rounds, once for
    // both threads, whether there is another one, and gives its clock. A loop that throws leaves the barrier, so that the
    // other one ends at its next pass, and its exception is what the test reports.
    [Fact]
    public async Task Wait_for_a_position_that_a_failover_lost_never_succeeds_by_the_same_sequence_of_the_next_leadership()
    {
        const int MostRounds = 50_000;
        var budget = TimeSpan.FromSeconds(2);
        var racing = Stopwatch.StartNew();
        var waiting = new ConcurrentQueue<Task>();
        var rounds = 0;
        var after = LeadershipLine.TryCreate([new LatticePersistenceLeadership(1, 0), new LatticePersistenceLeadership(2, 1)])!;
        var lost = new LatticePosition(History, 1, 2);
        var succeeded = 0;
        var ended = false;
        PositionClock? clock = null;
        Exception? failure = null;

        using var barrier = new Barrier(2, _ =>
        {
            ended = Volatile.Read(ref failure) is not null || rounds == MostRounds || (rounds > 0 && racing.Elapsed >= budget);

            if (!ended)
            {
                clock = new PositionClock(History, ReadyLifecycle.Of(this)) { Leaderships = Before, Follows = true };
                clock.Publish(1);
                rounds++;
            }
        });

        var returning = OwnThread.Run(() => Race(() =>
        {
            clock!.Continue(after);
            clock.Publish(2);
            clock.Wake();
        }));
        var waiter = OwnThread.Run(() => Race(() =>
        {
            try
            {
                waiting.Enqueue(clock!.WaitAsync(lost, Hour, CancellationToken.None).AsTask());
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.HistoryMismatch)
            {
                // The new line was there at the call.
            }
        }));

        await Task.WhenAll(returning, waiter).WaitAsync(Bound);

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        foreach (var wait in waiting)
        {
            if (await Record.ExceptionAsync(() => wait.WaitAsync(Bound)) is not LatticeException { Error: LatticeErrorEnum.HistoryMismatch })
            {
                succeeded++;
            }
        }

        Assert.True(rounds > 0, "The threads raced no round.");
        Assert.True(succeeded == 0, $"{succeeded} of {rounds} waits did not end in HistoryMismatch.");

        // One side of the race: every round after the barrier lets it pass, until the barrier ends the race.
        void Race(Action round)
        {
            try
            {
                while (true)
                {
                    barrier.SignalAndWait();

                    if (Volatile.Read(ref ended))
                    {
                        return;
                    }

                    round();
                }
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref failure, exception, null);
                barrier.RemoveParticipant();
            }
        }
    }
}
