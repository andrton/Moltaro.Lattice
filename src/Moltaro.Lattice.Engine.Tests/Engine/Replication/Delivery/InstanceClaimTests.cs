using Moltaro.Lattice.Engine.Delivery;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery.DeliveryTransactions;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

// Whose the claim of a lost child is (docs/design/milestone-1-engine-contract.md, "The claims of lost children").
public sealed class InstanceClaimTests
{
    private const int Length = 100;

    private readonly DeliveryTail _tail = new();

    // Both applied the change, and only the other one confirmed it: nothing but the claim of the child holds it.
    [Fact]
    public void A_child_that_comes_back_takes_its_own_claim_and_not_a_higher_one_of_another_child()
    {
        var (child, other) = (Guid.NewGuid(), Guid.NewGuid());
        lock (_tail.Writes)
        {
            var (unconfirmed, confirmed) = (Subscribe(0), Subscribe(0));
            Append(_tail, 1, Length);
            confirmed.Sent = 1;
            Assert.True(_tail.Acknowledge(confirmed, 1));
            _tail.Leave(unconfirmed, child);
            _tail.Leave(confirmed, other);

            Assert.NotNull(_tail.Resume(child, applied: 1, published: 1, () => { }));

            Assert.Equal((1, 0L), (_tail.ClaimCount, _tail.PendingBytes));
        }
    }

    [Fact]
    public void An_instance_whose_two_connections_ended_has_the_claim_of_the_later_end_alone()
    {
        var instance = Guid.NewGuid();
        lock (_tail.Writes)
        {
            var earlier = Subscribe(0);
            Append(_tail, 1, Length);
            var later = Subscribe(1);
            _tail.Leave(earlier, instance);
            Assert.True(_tail.PendingBytes > 0);
            _tail.Leave(later, instance);

            Assert.Equal((1, 0L), (_tail.ClaimCount, _tail.PendingBytes));
        }
    }

    private DeliveryCursor Subscribe(ulong position)
    {
        var cursor = _tail.Subscribe(position, () => { });
        _tail.EndCapture(cursor);
        return cursor;
    }
}
