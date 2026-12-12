using Moltaro.Lattice.Engine.Delivery;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

public sealed class DeliveryLimitTests
{
    private const long Ceiling = 33_554_432;

    [Theory(Skip = ReplicationNodes.DeliveryPending)]
    [InlineData(null, null)]
    [InlineData(4_194_304L, null)]
    [InlineData(5 * Ceiling - 1, null)]
    [InlineData(5 * Ceiling, null)]
    [InlineData(5 * Ceiling + 1, null)]
    [InlineData(5 * Ceiling + 5, null)]
    [InlineData(4_194_304L, 1L)]
    [InlineData(4_194_304L, long.MaxValue)]
    public async Task The_master_uses_the_effective_budget_at_open_unless_given_an_explicit_limit(long? memory, long? limit)
    {
        await using var master = await DeliveryMaster.OpenAsync(limit, memory);
        var expected = limit ?? Math.Min(Ceiling, master.Counters.MemoryLimit / 5);
        Assert.Equal(expected, master.Parts!.Delivery.ByteLimit);
    }

    // With a 20-byte header the encoded lengths are 100, 40 and 30. A threshold of 70
    // includes the smaller two even when the publication of the largest comes last.
    [Theory(Skip = ReplicationNodes.DeliveryPending)]
    [InlineData(69, false)]
    [InlineData(70, true)]
    [InlineData(71, true)]
    [InlineData(100, true)]
    [InlineData(long.MaxValue, true)]
    public void Increasing_the_allowance_keeps_every_eligible_child(long limit, bool eligible)
    {
        foreach (var lengths in new[] { new[] { 100, 40, 30 }, new[] { 40, 30, 100 } })
        {
            var tail = Tail(limit);
            var cursor = tail.Subscribe(0);
            tail.EndCapture(cursor);

            for (var index = 0; index < lengths.Length; index++)
            {
                Append(tail, (ulong)index + 1, lengths[index] - 20);
                if (index < 2)
                {
                    Assert.True(tail.Retains);
                }
            }

            Assert.Equal(eligible, tail.Retains);
            Assert.Equal(eligible ? 170 : 0, tail.PendingBytes);
            tail.Unsubscribe(cursor);
        }
    }

    [Fact(Skip = ReplicationNodes.DeliveryPending)]
    public void Only_one_maximum_is_free_and_the_later_equal_maximum_survives_release()
    {
        var tail = Tail(100);
        var child = tail.Subscribe(0);
        tail.EndCapture(child);
        Append(tail, 1, 80);
        Append(tail, 2, 80);
        Assert.Equal(200, tail.PendingBytes);

        child.Sent = 1;
        Assert.True(tail.Acknowledge(child, 1));
        Append(tail, 3, 80);
        Assert.Equal(200, tail.PendingBytes);

        Append(tail, 4, 1);
        Assert.False(tail.Retains);
        Assert.Equal(0, tail.PendingBytes);
        Assert.False(tail.Acknowledge(child, 1));
    }

    [Fact(Skip = ReplicationNodes.DeliveryPending)]
    public void Releasing_the_largest_recomputes_the_allowance_for_each_remaining_suffix()
    {
        var tail = Tail(80);
        var oldest = tail.Subscribe(0);
        tail.EndCapture(oldest);
        Append(tail, 1, 180);
        Append(tail, 2, 30);
        Append(tail, 3, 10);
        Assert.Equal(280, tail.PendingBytes);

        oldest.Sent = 1;
        Assert.True(tail.Acknowledge(oldest, 1));
        var loading = tail.Subscribe(3);
        Append(tail, 4, 31);
        // 50 + 30 + 51 less 51 is still 80.
        Assert.Equal(131, tail.PendingBytes);
        Assert.Equal(2, tail.CursorCount);
        Append(tail, 5, 1);
        Assert.Equal(1, tail.CursorCount);
        Assert.Equal(1, tail.ActiveCaptures);
        Assert.Equal(72, tail.PendingBytes);
        Assert.False(tail.Acknowledge(oldest, 1));
        tail.Unsubscribe(loading);
    }

    [Fact(Skip = ReplicationNodes.DeliveryPending)]
    public void Two_oversized_transactions_revoke_every_tied_laggard_but_leave_the_later_capture()
    {
        var tail = Tail(40);
        var streaming = tail.Subscribe(0);
        tail.EndCapture(streaming);
        var loading = tail.Subscribe(0);
        Append(tail, 1, 21);
        var recent = tail.Subscribe(1);
        Append(tail, 2, 22);

        Assert.Equal(1, tail.ActiveCaptures);
        Assert.Equal(1, tail.CursorCount);
        Assert.Equal(42, tail.PendingBytes);
        tail.Unsubscribe(streaming);
        tail.Unsubscribe(loading);
        Assert.Equal(42, tail.PendingBytes);
        tail.Unsubscribe(recent);
        Assert.Equal(0, tail.PendingBytes);
    }

    [Theory(Skip = ReplicationNodes.DeliveryPending)]
    [InlineData(200)]
    [InlineData(50)]
    public void The_next_largest_still_counts_as_free_after_the_first_maximum_is_acknowledged(int firstLength)
    {
        var tail = Tail(80);
        var child = tail.Subscribe(0);
        tail.EndCapture(child);
        Append(tail, 1, firstLength - 20);
        Append(tail, 2, 50 - 20);
        Append(tail, 3, 30 - 20);
        child.Sent = 1;
        Assert.True(tail.Acknowledge(child, 1));

        // The remaining 50 is larger than every later append. Removing it by mistake
        // would charge 30 + 22 + 22 plus at least 20 extra bytes.
        Append(tail, 4, 22 - 20);
        Append(tail, 5, 22 - 20);
        Assert.Equal(124, tail.PendingBytes);
        Assert.Equal(1, tail.CursorCount);
        Append(tail, 6, 21 - 20);
        Assert.False(tail.Retains);
        Assert.Equal(0, tail.PendingBytes);
    }

    private static DeliveryTail Tail(long limit) =>
        new(limit, TimeSpan.FromSeconds(30), new Lock(), new ControlledTime());
}
