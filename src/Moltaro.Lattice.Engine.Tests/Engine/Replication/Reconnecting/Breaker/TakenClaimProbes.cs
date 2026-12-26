using Moltaro.Lattice.Engine.Delivery;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "when a write comes after the loss, the claim ends SlowPeerTimeout after that write" and "what both lack
// is held either way" (docs/design/milestone-1-engine-contract.md, "The claims of lost children"), where the claims of two
// children lie at different heights and either comes back first.
public sealed class TakenClaimProbes
{
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(30);

    // Two children apply change 1, and lose the master before the confirmation of the first arrived. The second lacks only
    // change 2, which is eleven seconds old when it is back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_child_goes_on_within_the_time_of_what_it_lacks_whether_another_child_came_back_before_or_not(bool otherIsBack)
    {
        var (firstInstance, secondInstance) = (Guid.NewGuid(), Guid.NewGuid());
        var time = new ControlledTime();
        var tail = new DeliveryTail(long.MaxValue, PeerTimeout, new Lock(), time);
        lock (tail.Writes)
        {
            var (first, second) = (Follow(tail), Follow(tail));
            DeliveryTransactions.Append(tail, 1, 100);
            first.Sent = second.Sent = 1;
            Assert.True(tail.Acknowledge(second, 1));
            tail.Leave(first, firstInstance);
            tail.Leave(second, secondInstance);
        }

        Pass(time, 10);
        DeliveryCursor? back = null;
        if (otherIsBack)
        {
            lock (tail.Writes)
            {
                back = tail.Resume(firstInstance, applied: 1, published: 1, () => { });
                Assert.NotNull(back);
            }
        }

        Pass(time, 10);
        lock (tail.Writes)
        {
            DeliveryTransactions.Append(tail, 2, 100);
            if (back is not null)
            {
                back.Sent = 2;
                Assert.True(tail.Acknowledge(back, 2));
            }
        }

        Pass(time, 11);
        lock (tail.Writes)
        {
            Assert.NotNull(tail.Resume(secondInstance, applied: 1, published: 2, () => { }));
        }
    }

    private static DeliveryCursor Follow(DeliveryTail tail)
    {
        var cursor = tail.Subscribe(0, () => { });
        tail.EndCapture(cursor);
        return cursor;
    }

    private static void Pass(ControlledTime time, int seconds)
    {
        time.Advance(TimeSpan.FromSeconds(seconds));
        time.DeliverDueTimers();
    }
}
