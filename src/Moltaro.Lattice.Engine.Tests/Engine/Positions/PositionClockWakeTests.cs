using Moltaro.Lattice.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Positions;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Positions;

// A wake reaches every wait of the clock, also one that nothing has changed for: a child that loaded again is Ready before
// it wakes its waits, and a wait can begin between the two (docs/design/write-path.md, "Waiting for a published position").
// Such a wait goes on within the time it began with, and waits for a signal instead of looking again and again.
public sealed class PositionClockWakeTests
{
    // More than the waits of a test look at their clock. A wait that looks again and again fails by it.
    private const int MostLooks = 200;

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    private readonly ControlledTime _time;
    private readonly InstanceLifecycle _lifecycle;
    private readonly PositionClock _clock;

    public PositionClockWakeTests()
    {
        _time = new ControlledTime
        {
            BeforeEachTimestamp = () => Assert.True(_time!.LookCount < MostLooks, "The wait looks at its clock again and again."),
        };
        _lifecycle = ReadyLifecycle.Of(this);
        _clock = new PositionClock(1, _lifecycle, _time);
    }

    // The wait reads its clock in the hold of the gate in which it finds that its position has not come.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_wait_woken_without_a_change_ends_when_its_position_is_published_also_before_the_wait_has_registered_again(bool beforeIt)
    {
        using var looking = new HeldEngineCallback();
        var waiting = WaitFor(1);

        if (beforeIt)
        {
            _time.OnNextTimestamp(looking.Hold);
            _clock.WakeAll();
            await looking.ReachedAsync();
        }
        else
        {
            await WakeAsync(waiting);
        }

        _clock.Publish(1);
        _clock.Wake();
        looking.Release();

        await waiting.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_wait_woken_without_a_change_looks_at_its_clock_a_few_times_and_not_again_before_the_next_wake()
    {
        const int Wakes = 10;
        var waiting = WaitFor(1);
        var looks = _time.LookCount;

        for (var wake = 0; wake < Wakes; wake++)
        {
            await WakeAsync(waiting);
        }

        Assert.InRange(_time.LookCount - looks, Wakes, 5 * Wakes);
    }

    [Fact]
    public async Task A_wait_woken_without_a_change_times_out_at_the_deadline_that_counts_from_its_call()
    {
        var left = 0.4 * Second;
        var waiting = WaitFor(1);

        _time.Advance(Second - left);
        await WakeAsync(waiting);
        Assert.True(_time.HasTimerDueIn(left), $"The wait had {left} left when it was woken: {_time.Describe()}.");

        _time.Advance(left - Tick);
        Assert.Equal(0, _time.DeliverDueTimers());
        Assert.False(waiting.IsCompleted);

        _time.Advance(Tick);
        _time.DeliverDueTimers();
        await EndsAsync(waiting, LatticeErrorEnum.SynchronizationTimeout);
    }

    [Fact]
    public async Task Waits_of_one_target_go_on_over_two_wakes_and_all_end_when_it_is_published()
    {
        Task[] waits = [WaitFor(1), WaitFor(1), WaitFor(1)];

        await WakeAsync(waits);
        await WakeAsync(waits);
        _clock.Publish(1);
        _clock.Wake();

        await Task.WhenAll(waits).WaitAsync(Bound);
    }

    // The publication has reached the wait and has not notified it, and the time of the wait is up before the wake.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wait_that_a_publication_reached_is_decided_by_the_time_of_it_when_a_wake_notifies_it_later(bool inTime)
    {
        var waiting = WaitFor(1);

        _time.Advance(inTime ? Second : Second + Tick);
        _clock.Publish(1);
        _time.Advance(Second);
        _clock.WakeAll();

        if (inTime)
        {
            await waiting.WaitAsync(Bound);
        }
        else
        {
            await EndsAsync(waiting, LatticeErrorEnum.SynchronizationTimeout);
        }
    }

    [Fact]
    public async Task A_wait_woken_without_a_change_ends_by_its_token_when_that_was_cancelled_before_the_wake()
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = WaitFor(1, cancellation.Token);
        using var notification = new HeldCancellation(cancellation.Token);
        var cancelling = cancellation.CancelAsync();
        await notification.ReachedAsync();

        _clock.WakeAll();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(cancellation.Token, cancelled.CancellationToken);
        notification.Release();
        await cancelling.WaitAsync(Bound);
    }

    [Theory]
    [InlineData(LatticeDatabaseStateEnum.Closed)]
    [InlineData(LatticeDatabaseStateEnum.Faulted)]
    public async Task A_wait_woken_without_a_change_ends_with_the_instance(LatticeDatabaseStateEnum end)
    {
        var waiting = WaitFor(1);
        await WakeAsync(waiting);

        Assert.True(end == LatticeDatabaseStateEnum.Closed ? _lifecycle.TryClose() : _lifecycle.TryFault());
        _clock.WakeAll();

        await EndsAsync(waiting, LatticeErrorEnum.Unavailable);
    }

    private Task WaitFor(ulong sequence, CancellationToken token = default) => _clock.WaitAsync(_clock.At(sequence), Second, token).AsTask();

    // Returns once every wait, all those of the clock, waits for a signal again: each has armed a timer since and no other is left.
    private async Task WakeAsync(params Task[] waits)
    {
        var armed = _time.ArmCount;

        _clock.WakeAll();

        await Eventually.HoldsAsync(
            () => Array.Exists(waits, wait => wait.IsCompleted) || (_time.ArmCount, _time.ArmedTimers) == (armed + waits.Length, waits.Length),
            () => $"Not every wait that was woken waits again: {_time.Describe()}.");
        Assert.All(waits, wait => Assert.False(wait.IsCompleted, $"A wait that was woken does not wait again: {wait.Status}. {wait.Exception?.InnerException?.Message}"));
    }

    private static async Task EndsAsync(Task waiting, LatticeErrorEnum error)
    {
        var failure = await Assert.ThrowsAsync<LatticeException>(() => waiting.WaitAsync(Bound));
        Assert.Equal(error, failure.Error);
    }
}
