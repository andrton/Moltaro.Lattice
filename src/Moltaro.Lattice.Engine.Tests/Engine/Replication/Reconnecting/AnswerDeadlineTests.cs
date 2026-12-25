using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A master can take the connection of a child and never answer its Hello: one that closes on Windows leaves such
// connections in its queue. The child waits for the answer no longer than its OpenTimeout, on its clock of delivery. The
// same wait in an open is held by Opening.OpenTimeoutTests.
public sealed class AnswerDeadlineTests
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    [Fact]
    public async Task A_child_that_comes_back_gives_up_a_master_that_never_answers_when_its_OpenTimeout_has_passed_and_tries_again()
    {
        var delivery = new ControlledTime();
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.FromChild = async (pass, frame) =>
        {
            if (pass.Number == 2)
            {
                await Task.Delay(Timeout.Infinite);
            }

            return frame;
        };
        await using var child = await ReplicationNodes.OpenChildAsync(
            ChildOptions(link.Address, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), OpenTimeout),
            new EngineTestInputs { DeliveryTime = delivery });

        link.Cut();
        var silent = await link.PassAsync(2);
        await Eventually.HoldsAsync(() => silent.FromChild.Any(frame => frame.Kind == FrameKindEnum.Hello), "The child sent no Hello.");
        await Eventually.HoldsAsync(() => delivery.HasTimerDueIn(OpenTimeout), "The child waits for the answer to its Hello without a deadline.");
        delivery.Advance(OpenTimeout - Tick);
        delivery.DeliverDueTimers();
        Assert.Equal(2, link.Attempts);
        Assert.True(delivery.HasTimerDueIn(Tick), "The child gave its master up before its OpenTimeout had passed.");

        delivery.Advance(Tick);
        delivery.DeliverDueTimers();
        await silent.ChildEndedAsync();
        await PausedNodes.PassPauseAsync(link, delivery, 100);
        await ResumedAsync(child, link, pass: 3);
    }
}
