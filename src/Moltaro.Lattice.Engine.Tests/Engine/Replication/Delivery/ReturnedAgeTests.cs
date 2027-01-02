using Moltaro.Lattice.Engine.Delivery;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// From when the age of the change counts that a child lacks when it comes back (docs/design/milestone-1-engine-contract.md,
// "The claims of lost children"). In both tests the change is older than the timeout, because the master did not read a
// child meanwhile.
public sealed class ReturnedAgeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly Guid _instance = Guid.NewGuid();
    private readonly ControlledTime _time = new();
    private readonly DeliveryTail _tail;

    public ReturnedAgeTests() => _tail = new DeliveryTail(long.MaxValue, Timeout, new Lock(), _time);

    // One second before the loss and one after it are the age the claim has.
    [Fact]
    public void A_child_that_takes_its_claim_back_has_what_was_left_of_the_time_of_that_claim()
    {
        var child = Subscribe();
        Append(_tail, 1, 1);
        _tail.StopReading(child);
        Pass(2 * Timeout);
        _tail.ReadOn(child);
        Pass(Second);
        lock (_tail.Writes)
        {
            _tail.Leave(child, _instance);
        }

        Pass(Second);
        var returned = Resume();
        Assert.Equal(1, _tail.CursorCount);

        Pass(Second - Tick);
        _tail.EnsureCanSend(returned);
        Pass(Tick);
        Assert.Throws<IOException>(() => _tail.EnsureCanSend(returned));
        Assert.False(_tail.Retains);
    }

    // The change is held only for the child the master does not read.
    [Fact]
    public void A_child_that_comes_back_without_a_claim_has_the_whole_timeout_for_an_old_change_held_for_another()
    {
        var unread = Subscribe();
        Append(_tail, 1, 1);
        _tail.StopReading(unread);
        Pass(2 * Timeout);
        var returned = Resume();

        Pass(Timeout - Tick);
        _tail.EnsureCanSend(returned);
        Pass(Tick);
        Assert.Throws<IOException>(() => _tail.EnsureCanSend(returned));
        Assert.NotNull(unread.Block);
    }

    private DeliveryCursor Subscribe()
    {
        var cursor = _tail.Subscribe(0, () => { });
        _tail.EndCapture(cursor);
        return cursor;
    }

    // A child that has applied nothing yet comes back, where one change is published.
    private DeliveryCursor Resume()
    {
        lock (_tail.Writes)
        {
            var cursor = _tail.Resume(_instance, applied: 0, published: 1, () => { });
            Assert.NotNull(cursor);
            return cursor;
        }
    }

    private void Pass(TimeSpan time)
    {
        _time.Advance(time);
        _time.DeliverDueTimers();
    }
}
