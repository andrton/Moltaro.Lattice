using Moltaro.Lattice.Engine.Delivery;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// The time in which the master does not read a child is left out of the age of the oldest change that child has not
// confirmed (docs/design/milestone-1-engine-contract.md, "A pause of the reading", "The tail of the children").
public sealed class UnreadTimeTests
{
    private const int Limit = 100;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly ControlledTime _time = new();
    private readonly DeliveryTail _tail;

    public UnreadTimeTests() => _tail = new DeliveryTail(Limit, Timeout, new Lock(), _time);

    // Three times in a row, each longer than the timeout.
    [Fact]
    public void Time_in_which_a_child_is_not_read_does_not_age_its_oldest_change_and_the_time_before_and_after_does()
    {
        var child = Subscribe(0);
        Append(_tail, 1, 1);
        Pass(Second);
        for (var wait = 0; wait < 3; wait++)
        {
            NotReading(child, 2 * Timeout);
            Assert.Equal(1, _tail.CursorCount);
        }

        Pass(Timeout - Second - Tick);
        _tail.EnsureCanSend(child);
        Assert.Equal(1, _tail.CursorCount);
        Pass(Tick);
        Assert.False(_tail.Retains);
        Assert.Throws<IOException>(() => _tail.EnsureCanSend(child));
    }

    [Fact]
    public void A_change_published_while_a_child_is_not_read_ages_from_when_it_is_read_again()
    {
        var child = Subscribe(0);
        _tail.StopReading(child);
        Pass(Second);
        Append(_tail, 1, 1);
        Pass(2 * Timeout);
        _tail.ReadOn(child);

        Pass(Timeout - Tick);
        Assert.Equal(1, _tail.CursorCount);
        Pass(Tick);
        Assert.False(_tail.Retains);
    }

    // The change after the confirmed one was published in the same time, and is no older than that one was.
    [Fact]
    public void A_change_after_a_confirmed_one_keeps_the_time_that_was_left_out()
    {
        var child = Subscribe(0);
        Append(_tail, 1, 1);
        _tail.StopReading(child);
        Pass(Second);
        Append(_tail, 2, 1);
        child.Sent = 2;
        Pass(2 * Timeout);
        _tail.ReadOn(child);

        Assert.True(_tail.Acknowledge(child, 1));
        Pass(Timeout - Tick);
        Assert.Equal(1, _tail.CursorCount);
        Pass(Tick);
        Assert.False(_tail.Retains);
    }

    // The child that is not read holds the oldest change, long past the timeout. The other confirmed that one in time and
    // owes the next.
    [Fact]
    public void Another_child_ends_when_its_own_oldest_change_is_of_age()
    {
        var unread = Subscribe(0);
        var other = Subscribe(0);
        Append(_tail, 1, 1);
        other.Sent = 1;
        Assert.True(_tail.Acknowledge(other, 1));
        _tail.StopReading(unread);
        Pass(2 * Timeout);
        Append(_tail, 2, 1);

        Pass(Timeout - Tick);
        _tail.EnsureCanSend(unread);
        _tail.EnsureCanSend(other);
        Assert.Equal(2, _tail.CursorCount);
        Pass(Tick);
        Assert.NotNull(unread.Block);
        Assert.Null(other.Block);

        _tail.ReadOn(unread);
        Pass(Timeout);
        Assert.False(_tail.Retains);
        Assert.Equal(0, _time.LiveTimers);
    }

    // What is kept, less its largest transaction, passes the limit.
    [Fact]
    public void The_byte_limit_ends_a_child_that_is_not_read()
    {
        var child = Subscribe(0);
        _tail.StopReading(child);
        for (var sequence = 1UL; _tail.Retains; sequence++)
        {
            Assert.InRange(_tail.PendingBytes, 0, 2 * Limit);
            Append(_tail, sequence, 1);
        }

        Assert.Null(child.Block);
        _tail.ReadOn(child);
    }

    // Another child goes on confirming, so the master has let go of what the ended one lacked before it reads that one on.
    [Fact]
    public void A_child_ended_by_the_byte_limit_while_it_is_not_read_leaves_the_other_child_alone()
    {
        var unread = Subscribe(0);
        var other = Subscribe(0);
        _tail.StopReading(unread);
        for (var sequence = 1UL; sequence <= 1000; sequence++)
        {
            Append(_tail, sequence, 1);
            other.Sent = sequence;
            Assert.True(_tail.Acknowledge(other, sequence - 1));
        }

        _tail.ReadOn(unread);
        Assert.Equal(1, _tail.CursorCount);
        Pass(Timeout - Tick);
        Assert.Equal(1, _tail.CursorCount);
        Pass(Tick);
        Assert.False(_tail.Retains);
    }

    // One of them lacks every change and was not read while they were published, one lacks the later half and one the last ten.
    [Fact]
    public void Each_child_ends_when_its_own_oldest_change_is_of_age_however_many_changes_lie_before_it()
    {
        const int Changes = 1000;
        var apart = TimeSpan.FromMilliseconds(1);
        var tail = new DeliveryTail(long.MaxValue, Timeout, new Lock(), _time);
        DeliveryCursor[] children = [tail.Subscribe(0), tail.Subscribe(0), tail.Subscribe(0)];
        ulong[] confirmed = [0, Changes / 2, Changes - 10];
        tail.StopReading(children[0]);
        for (var sequence = 1UL; sequence <= Changes; sequence++)
        {
            Pass(apart);
            Append(tail, sequence, 1);
        }

        tail.ReadOn(children[0]);
        for (var child = 1; child < children.Length; child++)
        {
            children[child].Sent = Changes;
            Assert.True(tail.Acknowledge(children[child], confirmed[child]));
        }

        // The timer still wakes for the first change, which the two confirmed after it was armed.
        Pass(Timeout - (Changes - 1) * apart);
        Assert.Equal(3, tail.CursorCount);
        Pass(Changes / 2 * apart - Tick);
        Assert.Equal(3, tail.CursorCount);
        Pass(Tick);
        Assert.Equal([children[0], children[2]], children.Where(child => child.Block is not null));
        Pass(((Changes / 2) - 10) * apart - Tick);
        Assert.Equal(2, tail.CursorCount);
        Pass(Tick);
        Assert.Equal([children[0]], children.Where(child => child.Block is not null));
        Pass(9 * apart - Tick);
        Assert.Equal(1, tail.CursorCount);
        Pass(Tick);
        Assert.False(tail.Retains);
        Assert.Equal(0, _time.LiveTimers);
    }

    // The timer wakes for nobody while the only child that owes a confirmation is not read.
    [Fact]
    public void No_timer_is_armed_for_a_child_that_is_not_read()
    {
        var child = Subscribe(0);
        Append(_tail, 1, 1);
        _tail.StopReading(child);
        Pass(Timeout);
        Assert.Equal(0, _time.ArmedTimers);

        _tail.ReadOn(child);
        Assert.True(_time.HasTimerDueIn(Timeout));
    }

    private DeliveryCursor Subscribe(ulong position)
    {
        var cursor = _tail.Subscribe(position);
        _tail.EndCapture(cursor);
        return cursor;
    }

    private void NotReading(DeliveryCursor child, TimeSpan time)
    {
        _tail.StopReading(child);
        Pass(time);
        _tail.ReadOn(child);
    }

    private void Pass(TimeSpan time)
    {
        _time.Advance(time);
        _time.DeliverDueTimers();
    }
}
