using Moltaro.Lattice.Engine.Delivery;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

public sealed class DeliveryDeadlineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    [Theory(Skip = ReplicationNodes.DeliveryPending)]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void A_late_applied_cannot_save_a_child_when_timer_delivery_is_delayed(int offset, bool accepted)
    {
        var time = new ControlledTime();
        var tail = new DeliveryTail(100, Timeout, new Lock(), time);
        var cursor = tail.Subscribe(0);
        tail.EndCapture(cursor);
        Append(tail, 1, 1);
        cursor.Sent = 1;
        time.Advance(Timeout + TimeSpan.FromTicks(offset));

        Assert.Equal(accepted, tail.Acknowledge(cursor, 1));
        Assert.Equal(accepted, tail.Retains);
        Assert.Equal(0, tail.PendingBytes);
        tail.Unsubscribe(cursor);
    }

    [Theory(Skip = ReplicationNodes.DeliveryPending)]
    [InlineData(0)]
    [InlineData(1)]
    public void A_timer_alone_expires_the_oldest_claim_and_preserves_a_later_capture(int offset)
    {
        var time = new ControlledTime();
        var tail = new DeliveryTail(100, Timeout, new Lock(), time);
        var first = tail.Subscribe(0);
        tail.EndCapture(first);
        Append(tail, 1, 1);
        time.Advance(TimeSpan.FromSeconds(1));
        var later = tail.Subscribe(1);
        Append(tail, 2, 2);
        tail.Wake();

        time.Advance(TimeSpan.FromSeconds(2) - Tick);
        time.DeliverDueTimers();
        Assert.Equal(2, tail.CursorCount);
        Assert.Equal(43, tail.PendingBytes);
        time.Advance(Tick + TimeSpan.FromTicks(offset));
        time.DeliverDueTimers();
        Assert.Equal(1, tail.CursorCount);
        Assert.Equal(1, tail.ActiveCaptures);
        Assert.Equal(22, tail.PendingBytes);

        time.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(offset));
        time.DeliverDueTimers();
        Assert.False(tail.Retains);
        Assert.Equal(0, tail.ActiveCaptures);
        Assert.Equal(0, tail.PendingBytes);
        Assert.Equal(0, tail.CapacityBytes);
        Assert.Equal(0, tail.MetadataCapacityBytes);
        Assert.Equal(0, time.ArmedTimers);
        tail.Unsubscribe(later);
    }

    [Fact(Skip = ReplicationNodes.DeliveryPending)]
    public void A_queued_expiry_for_an_acknowledged_change_cannot_end_the_next_change_early()
    {
        var time = new ControlledTime();
        var tail = new DeliveryTail(100, Timeout, new Lock(), time);
        var cursor = tail.Subscribe(0);
        tail.EndCapture(cursor);
        Append(tail, 1, 1);
        time.Advance(TimeSpan.FromSeconds(1));
        Append(tail, 2, 2);
        tail.Wake();
        cursor.Sent = 2;

        time.Advance(TimeSpan.FromSeconds(2) - Tick);
        var stale = time.QueueNotification();
        Assert.True(tail.Acknowledge(cursor, 1));
        tail.Wake();
        time.Advance(Tick);
        stale();
        Assert.Equal(1, tail.CursorCount);
        Assert.Equal(22, tail.PendingBytes);

        time.Advance(TimeSpan.FromSeconds(1) - Tick);
        time.DeliverDueTimers();
        Assert.True(tail.Retains);
        time.Advance(Tick);
        time.DeliverDueTimers();
        Assert.False(tail.Retains);
        Assert.Equal(0, tail.PendingBytes);
    }

    [Fact(Skip = ReplicationNodes.DeliveryPending)]
    public void An_applied_moves_expiry_to_the_next_publication_time_without_restarting_its_age()
    {
        var time = new ControlledTime();
        var tail = new DeliveryTail(100, Timeout, new Lock(), time);
        var cursor = tail.Subscribe(0);
        tail.EndCapture(cursor);
        Append(tail, 1, 1);
        time.Advance(TimeSpan.FromSeconds(1));
        Append(tail, 2, 2);
        cursor.Sent = 2;
        time.Advance(TimeSpan.FromSeconds(2) - Tick);
        Assert.True(tail.Acknowledge(cursor, 1));
        tail.Wake();

        time.Advance(TimeSpan.FromSeconds(1));
        time.DeliverDueTimers();
        Assert.Equal(22, tail.PendingBytes);
        time.Advance(Tick);
        time.DeliverDueTimers();
        Assert.False(tail.Retains);
    }
}
