using System.Diagnostics;
using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions.Breaker;

// Probes against the waits a child cannot decide: many callers wait for leaderships it does not know, beside
// callers that wait for what the child is about to apply, while the child goes on applying (docs/design/write-path.md,
// "Waiting for a published position"). Each ends by its own deadline, by its token or by the end of the node, no publication
// makes it look again, and nothing of it stays.
public sealed class UnknownLeadershipProbes(ITestOutputHelper output)
{
    private const ulong History = 0x0FED_CBA9_8765_4321;

    private const long Known = (1L << 32) | 7;

    private const int Waiters = 60;

    private const int Rounds = 200;

    [Fact]
    public async Task Waits_for_unknown_leaderships_look_once_until_their_own_end_while_real_positions_are_published()
    {
        var time = new ControlledTime();
        var clock = Clock(time, out _);
        using var cancellation = new CancellationTokenSource();
        var unknown = Enumerable.Range(1, Waiters).Select(second => clock.WaitAsync(Lost(second), TimeSpan.FromSeconds(second),
            second % 3 == 0 ? cancellation.Token : CancellationToken.None).AsTask()).ToArray();
        await Eventually.HoldsAsync(() => time.ArmedTimers == Waiters, "Not every wait armed its deadline.");
        var armed = time.ArmCount;

        for (var sequence = 1ul; sequence <= 1_000; sequence++)
        {
            clock.Publish(sequence);
            clock.Wake();
        }

        Assert.All(unknown, wait => Assert.False(wait.IsCompleted, "A publication ended a wait for a leadership the child does not know."));
        Assert.Equal(armed, time.ArmCount);

        await cancellation.CancelAsync();
        for (var second = 1; second <= Waiters; second++)
        {
            if (second % 3 == 0)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unknown[second - 1].WaitAsync(Bound));
            }
        }

        for (var second = 1; second <= Waiters; second++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            time.DeliverDueTimers();
            if (second % 3 != 0)
            {
                Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, (await Assert.ThrowsAsync<LatticeException>(() => unknown[second - 1].WaitAsync(Bound))).Error);
            }

            Assert.All(unknown.Skip(second).Where((_, place) => (second + place + 1) % 3 != 0), wait => Assert.False(wait.IsCompleted, "A wait ended before its deadline."));
        }

        await Eventually.HoldsAsync(() => time.LiveTimers == 0, "A wait that ended kept its timer.");
        Assert.Equal(armed, time.ArmCount);
    }

    // On the real clock, from many threads: the deadline, the token, the publication and the end of the node race for every
    // wait. The outcome each may have follows from its position alone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Waits_for_known_and_unknown_leaderships_all_end_in_time_as_publications_deadlines_tokens_and_the_end_of_the_node_race(bool loses)
    {
        var seed = Environment.TickCount;
        output.WriteLine($"Seed {seed}");
        var random = new Random(seed);
        var racing = Stopwatch.StartNew();
        for (var round = 0; round < Rounds; round++)
        {
            var clock = Clock(null, out var lifecycle);
            using var cancellation = new CancellationTokenSource();
            using var ending = new Barrier(3);
            var last = (ulong)random.Next(1, 200);
            var waits = Enumerable.Range(0, Waiters).Select(number =>
            {
                var known = number % 2 == 0;
                var position = known ? new LatticePosition(History, Known, (ulong)random.Next(1, 250)) : Lost(number);
                var token = random.Next(4) == 0 ? cancellation.Token : CancellationToken.None;
                var timeout = random.Next(3) == 0 ? TimeSpan.FromMilliseconds(random.Next(1, 5)) : TimeSpan.FromHours(1);
                return (known, position, token, timeout);
            }).ToArray();
            var outcomes = waits.Select(wait => Task.Run(async () =>
                await Record.ExceptionAsync(() => clock.WaitAsync(wait.position, wait.timeout, wait.token).AsTask()))).ToArray();
            var publishing = OwnThread.Run(() =>
            {
                ending.SignalAndWait(Bound);
                for (var sequence = 1ul; sequence <= last; sequence++)
                {
                    clock.Publish(sequence);
                    clock.Wake();
                }
            });
            var cancelling = OwnThread.Run(() =>
            {
                ending.SignalAndWait(Bound);
                cancellation.Cancel();
            });
            ending.SignalAndWait(Bound);
            await Task.WhenAll(publishing, cancelling).WaitAsync(Bound);
            if (loses)
            {
                lifecycle.Lose();
            }
            else
            {
                lifecycle.TryClose();
            }

            clock.WakeAll();
            var ended = await Task.WhenAll(outcomes).WaitAsync(Bound);
            for (var number = 0; number < waits.Length; number++)
            {
                Expect(waits[number].known && waits[number].position.Sequence <= last, waits[number].token.CanBeCanceled, loses, ended[number]);
            }
        }

        output.WriteLine($"{Rounds} rounds of {Waiters} waits in {racing.Elapsed}");
    }

    private static void Expect(bool published, bool cancels, bool loses, Exception? outcome)
    {
        switch (outcome)
        {
            case null:
                Assert.True(published, "A wait succeeded for a position that was not published.");
                break;
            case OperationCanceledException:
                Assert.True(cancels, "A wait was cancelled without a token.");
                break;
            case ObjectDisposedException:
                Assert.False(loses, "A wait found the node closed, which lost its master.");
                break;
            case LatticeException { Error: LatticeErrorEnum.Unavailable }:
                Assert.False(loses, "A wait found the node closed, which lost its master.");
                break;
            default:
                Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, Assert.IsType<LatticeException>(outcome).Error);
                break;
        }
    }

    // The clock of a child that knows one leadership.
    private static PositionClock Clock(ControlledTime? time, out InstanceLifecycle lifecycle)
    {
        lifecycle = ReadyLifecycle.Of(new object());
        return new PositionClock(History, lifecycle, time)
        {
            Leaderships = LeadershipLine.TryCreate([new LatticePersistenceLeadership(Known, 0)])!,
            Follows = true,
        };
    }

    // A position under a leadership the child does not know, whose sequence the child holds or soon will.
    private static LatticePosition Lost(int number) => new(History, ((2L + (number % 5)) << 32) | 9, (ulong)number);
}
