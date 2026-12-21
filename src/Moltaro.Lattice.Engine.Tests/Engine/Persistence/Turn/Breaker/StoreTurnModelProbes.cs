using Moltaro.Lattice.Engine.Writes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Turn.Breaker;

// StoreTurn against a model of its rule: one holder, waiters served in the order they joined, and a bounded waiter
// refused exactly when the bound has passed since the latest of its join, the last handover and the last progress. Each
// seed drives joins, cancellations, handovers, reports of progress and steps of the clock on one thread.
public sealed class StoreTurnModelProbes
{
    private const int Steps = 2_000;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Every_waiter_is_served_refused_or_cancelled_as_the_rule_says(int seed)
    {
        var random = new Random(seed);
        var time = new ControlledTime();
        var turn = new StoreTurn(time, Bound, waiting: null);
        var waiting = new List<Waiting>();
        Task? holder = null;
        var latest = time.GetTimestamp();
        var refused = 0;

        for (var step = 0; step < Steps; step++)
        {
            switch (random.Next(8))
            {
                case 0 or 1 or 2:
                    var cancel = new CancellationTokenSource();
                    var bounded = random.Next(5) != 0;
                    var entered = turn.EnterAsync(bounded ? time : null, cancel.Token);
                    if (holder is null)
                    {
                        Assert.True(entered.IsCompletedSuccessfully, "A free turn was not had at once.");
                        holder = entered;
                        latest = time.GetTimestamp();
                    }
                    else
                    {
                        waiting.Add(new Waiting(entered, cancel, bounded, time.GetTimestamp()));
                    }

                    break;

                case 3 when holder is not null:
                    turn.Leave();
                    latest = time.GetTimestamp();
                    holder = null;
                    if (waiting.Count != 0)
                    {
                        Assert.True(waiting[0].Entered.IsCompletedSuccessfully, "The turn did not go to the first waiter.");
                        holder = waiting[0].Entered;
                        waiting.RemoveAt(0);
                    }

                    break;

                case 4 when holder is not null:
                    turn.Progress.Report();
                    latest = time.GetTimestamp();
                    break;

                case 5 when waiting.Count != 0:
                    var index = random.Next(waiting.Count);
                    waiting[index].Cancel.Cancel();
                    Assert.True(waiting[index].Entered.IsCanceled, "A cancelled waiter went on waiting.");
                    waiting.RemoveAt(index);
                    break;

                default:
                    time.Advance(random.Next(4) == 0 ? Bound - TimeSpan.FromTicks(random.Next(3)) : TimeSpan.FromSeconds(random.Next(12)));
                    time.DeliverDueTimers();
                    var now = time.GetTimestamp();
                    foreach (var waiter in waiting.Where(waiter => waiter.Bounded && now - Math.Max(waiter.Joined, latest) >= Bound.Ticks).ToList())
                    {
                        Assert.True(waiter.Entered.IsFaulted, "A waiter past its bound went on waiting.");
                        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(waiter.Entered.Exception!.InnerException).Error);
                        waiting.Remove(waiter);
                        refused++;
                    }

                    break;
            }

            Assert.All(waiting, waiter => Assert.False(waiter.Entered.IsCompleted, "A waiter was settled before its time."));
        }

        Assert.True(refused > 0, "No waiter reached its bound: the steps do not cover the rule.");
    }

    private sealed record Waiting(Task Entered, CancellationTokenSource Cancel, bool Bounded, long Joined);
}
