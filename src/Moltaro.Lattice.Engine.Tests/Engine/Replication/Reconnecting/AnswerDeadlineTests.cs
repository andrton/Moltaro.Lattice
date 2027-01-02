using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A master can take the connection of a child and never answer its Hello: one that closes on Windows leaves such
// connections in its queue. The child waits for the answer no longer than its OpenTimeout, on its clock of delivery. The
// same wait in an open is held by Opening.OpenTimeoutTests.
public sealed class AnswerDeadlineTests
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_child_that_comes_back_gives_up_a_master_that_never_answers_when_its_OpenTimeout_has_passed_and_tries_again()
    {
        var delivery = new ControlledTime();
        await using var master = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime() });
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.FromChild = (pass, frame) => ValueTask.FromResult(pass.Number == 2 ? null : frame);
        await using var child = await OpenChildAsync(link, delivery);

        link.Cut();
        var silent = await AskedAsync(link, delivery);
        await ExpectGivenUpAsync(link, delivery, silent);
        await ResumedAsync(child, link, pass: 3);
    }

    // Waiting says that the master is there and has not come to the child yet. It arrives when more than half of the time
    // has passed, in the place of the answer, and nothing comes after it.
    [Fact]
    public async Task A_child_that_comes_back_waits_a_whole_OpenTimeout_again_from_a_Waiting()
    {
        var delivery = new ControlledTime();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var master = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime() });
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.FromMaster = async (pass, frame) =>
        {
            if (pass.Number != 2)
            {
                return frame;
            }

            await waiting.Task;
            return frame.Kind == FrameKindEnum.HelloReply ? WireFrame.Make(FrameKindEnum.Waiting, 0, 0, frame.StreamSequence, []) : null;
        };
        await using var child = await OpenChildAsync(link, delivery);

        link.Cut();
        var silent = await AskedAsync(link, delivery);
        delivery.Advance(OpenTimeout * 0.6);
        delivery.DeliverDueTimers();
        waiting.SetResult();

        await Eventually.HoldsAsync(() => delivery.HasTimerDueIn(OpenTimeout), "The child did not begin its OpenTimeout again at Waiting.");
        await ExpectGivenUpAsync(link, delivery, silent);
        await ResumedAsync(child, link, pass: 3);
    }

    // The clock of the child stands still, so its OpenTimeout does not end the wait.
    [Fact]
    public async Task A_child_that_closes_while_its_master_owes_it_an_answer_closes_at_once()
    {
        var delivery = new ControlledTime();
        await using var master = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime() });
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.FromChild = (pass, frame) => ValueTask.FromResult(pass.Number == 2 ? null : frame);
        await using var child = await OpenChildAsync(link, delivery);

        link.Cut();
        var silent = await AskedAsync(link, delivery);
        try
        {
            await child.CloseAsync().AsTask().WaitAsync(Bound);
            await silent.ChildEndedAsync();
            Assert.Equal(0, delivery.LiveTimers);
            Assert.Equal(2, link.Attempts);
        }
        finally
        {
            // A child that did not listen to its close would wait on, and the test with it.
            silent.Cut();
        }
    }

    private static Task<EngineDatabase> OpenChildAsync(ReturningLink link, ControlledTime delivery) =>
        ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), OpenTimeout),
            new EngineTestInputs { DeliveryTime = delivery });

    // The child is connected again, has sent its Hello and waits for the answer.
    private static async Task<LinkPass> AskedAsync(ReturningLink link, ControlledTime delivery)
    {
        var pass = await link.PassAsync(2);
        await Eventually.HoldsAsync(() => pass.FromChild.Any(frame => frame.Kind == FrameKindEnum.Hello), "The child sent no Hello.");
        await Eventually.HoldsAsync(() => delivery.HasTimerDueIn(OpenTimeout), "The child waits for the answer to its Hello without a deadline.");
        return pass;
    }

    // The child ends the connection when a whole OpenTimeout has passed from now, not a tick before, and tries again.
    private static async Task ExpectGivenUpAsync(ReturningLink link, ControlledTime delivery, LinkPass silent)
    {
        delivery.Advance(OpenTimeout - Tick);
        delivery.DeliverDueTimers();
        Assert.Equal(2, link.Attempts);
        Assert.True(delivery.HasTimerDueIn(Tick), "The child gave its master up before its OpenTimeout had passed.");

        delivery.Advance(Tick);
        delivery.DeliverDueTimers();
        await silent.ChildEndedAsync();
        await PausedNodes.PassPauseAsync(link, delivery, 100);
    }
}
