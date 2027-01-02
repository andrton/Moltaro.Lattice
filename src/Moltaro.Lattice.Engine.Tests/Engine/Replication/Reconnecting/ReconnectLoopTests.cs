using Moltaro.Lattice.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// When a child that lost its master tries to reach it again (LatticeDatabaseOptions.ShortestReconnectPause and
// LongestReconnectPause). The pauses run on the child's clock of delivery, which only the test moves.
public sealed class ReconnectLoopTests
{
    [Fact]
    public async Task A_child_that_lost_its_master_comes_back_by_itself_and_goes_on_from_the_position_it_has_applied()
    {
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);
        var applied = await InsertAsync(master, 1);
        await Eventually.AtAsync(child, applied.Position);

        link.Cut(refusing: true);
        var missed = new[] { await InsertAsync(master, 2), await InsertAsync(master, 3) };
        link.Refusing = false;

        var pass = await ResumedAsync(child, link);
        await Eventually.AtAsync(child, missed[1].Position);
        Assert.Equal([missed[0].Position.Sequence, missed[1].Position.Sequence], TransactionsOf(pass));
        var next = await InsertAsync(child, 4);
        Assert.Equal([1, 2, 3, 4], KeysOf(child));
        Assert.Equal(master.Position, next.Position);
    }

    // The network lost the connection, or the child itself ended one on which its master was silent.
    [Theory]
    [InlineData(LatticeStatusReasonEnum.ConnectionLost)]
    [InlineData(LatticeStatusReasonEnum.MasterTimeout)]
    public async Task A_child_says_how_it_lost_its_master_until_it_is_back(LatticeStatusReasonEnum reason)
    {
        var silence = new ControlledTime();
        await using var master = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime() });
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);

        // It tries again by itself, on the time of the machine; the test alone moves its silence.
        await using var child = await OpenChildAsync(link, new EngineTestInputs { SilenceTime = silence, DeliveryTime = TimeProvider.System });
        var waiting = child.WaitForPositionAsync(Ahead(master.Position, 1), ReplicationNodes.BeyondTheBound).AsTask();

        if (reason == LatticeStatusReasonEnum.MasterTimeout)
        {
            await GiveUpAsync(link, silence);
        }
        else
        {
            link.Cut(refusing: true);
        }

        await link.AttemptAsync(4);
        await ExpectAwayAsync(child, reason, held: 1, waiting);

        link.Refusing = false;
        await ResumedAsync(child, link);
        await InsertAsync(child, 2).WaitAsync(Bound);
        await waiting.WaitAsync(Bound);
    }

    // A connection that stands is no master yet: the Hello of the child has not reached it, or its answer the child.
    [Theory]
    [InlineData(ReturnPhaseEnum.Asking)]
    [InlineData(ReturnPhaseEnum.Answered)]
    public async Task A_child_stays_away_until_it_has_the_answer_of_its_master(int moment)
    {
        await using var nodes = await HeldReturn.OpenAsync((ReturnPhaseEnum)moment);
        var missed = await nodes.LoseAsync();
        var waiting = nodes.Child.WaitForPositionAsync(missed.Position, ReplicationNodes.BeyondTheBound).AsTask();

        await ExpectAwayAsync(nodes.Child, LatticeStatusReasonEnum.ConnectionLost, held: 1, waiting);

        await nodes.ReturnAsync(missed);
        await waiting.WaitAsync(Bound);
    }

    // The least and the greatest pause an option takes, equal ones included; a pause past the longest is the longest.
    [Theory]
    [InlineData(1, 1, new[] { 1, 1, 1 })]
    [InlineData(100, 450, new[] { 100, 200, 400, 450, 450 })]
    [InlineData(100, 400, new[] { 100, 200, 400, 400 })]
    [InlineData(86_400_000, 86_400_000, new[] { 86_400_000, 86_400_000 })]
    public async Task After_a_loss_the_child_tries_at_once_and_then_after_pauses_that_double_from_the_shortest_to_the_longest(int shortest, int longest, int[] pauses)
    {
        await using var nodes = await PausedNodes.OpenAsync(shortest, longest);

        nodes.Link.Cut(refusing: true);
        await nodes.Link.AttemptAsync(2);

        foreach (var pause in pauses)
        {
            await nodes.PassPauseAsync(pause);
        }

        nodes.Link.Refusing = false;
        await nodes.PassPauseAsync(longest);
        await ResumedAsync(nodes.Child, nodes.Link);
    }

    // Lost before the child had caught up, however long it stood, or before it stood for the longest pause, a connection is
    // one more attempt that failed: the pause goes on doubling, and the child does not try at once.
    [Fact]
    public async Task The_attempts_begin_again_at_once_after_a_connection_that_stood_for_the_longest_pause_with_the_child_caught_up_and_not_before()
    {
        const int Longest = 10_000;
        await using var nodes = await PausedNodes.OpenAsync(100, Longest);
        nodes.Link.Cut(refusing: true);
        await nodes.Link.AttemptAsync(2);
        await nodes.PassPauseAsync(100);
        var missed = await InsertAsync(nodes.Master, 2);

        var holding = true;
        nodes.Link.FromMaster = async (_, frame) =>
        {
            if (frame.Kind == FrameKindEnum.Transaction && Volatile.Read(ref holding))
            {
                await Task.Delay(Timeout.Infinite);
            }

            return frame;
        };
        nodes.Link.Refusing = false;
        await nodes.PassPauseAsync(200);
        var standing = await nodes.Link.PassAsync(2);
        await Eventually.HoldsAsync(() => TransactionsOf(standing).Length > 0, "The master did not resume the child.");
        await BackAsync(nodes.Child, nodes.Link, pass: 2);
        nodes.Pass(TimeSpan.FromMilliseconds(Longest));
        await nodes.LoseAsync(nextPause: 400);
        await nodes.PassPauseAsync(400);

        Volatile.Write(ref holding, false);
        nodes.Link.Refusing = false;
        await nodes.PassPauseAsync(800);
        await ResumedAsync(nodes.Child, nodes.Link, pass: 3);
        await Eventually.AtAsync(nodes.Child, missed.Position);
        nodes.Pass(TimeSpan.FromMilliseconds(Longest) - Tick);
        await nodes.LoseAsync(nextPause: 1_600);
        await nodes.PassPauseAsync(1_600);

        nodes.Link.Refusing = false;
        await nodes.PassPauseAsync(3_200);
        await ResumedAsync(nodes.Child, nodes.Link, pass: 4);
        nodes.Pass(TimeSpan.FromMilliseconds(Longest));
        var attempts = nodes.Link.Attempts;
        nodes.Link.Cut(refusing: true);
        await nodes.Link.AttemptAsync(attempts + 1);
        await nodes.PassPauseAsync(100);
    }

    // The master takes the child back each time, and nobody writes, so that the child has caught up at once.
    [Fact]
    public async Task A_child_that_loses_its_master_again_a_moment_after_each_return_tries_after_the_next_pause()
    {
        await using var nodes = await PausedNodes.OpenAsync(100, 400);
        nodes.Link.Cut();
        await ResumedAsync(nodes.Child, nodes.Link);

        var pass = 3;
        foreach (var pause in new[] { 100, 200, 400, 400 })
        {
            await nodes.LoseAsync(pause);
            nodes.Link.Refusing = false;
            await nodes.PassPauseAsync(pause);
            await ResumedAsync(nodes.Child, nodes.Link, pass++);
        }
    }

    // The follower holds in the middle of its end. That no attempt comes meanwhile is watched for a moment only: an
    // engine that connects too early and late enough passes.
    [Fact]
    public async Task The_next_connection_begins_only_after_all_that_followed_on_the_old_one_has_ended()
    {
        using var ending = new HeldEngineCallback();
        await using var master = await OpenMasterAsync();
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link, new EngineTestInputs { AfterMasterLost = ending.Hold });

        link.Cut();
        await ending.ReachedAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Equal(1, link.Attempts);

        ending.Release();
        await ResumedAsync(child, link);
    }

    // Its OpenTimeout is long over: a ready child waits for nobody, and nobody waits for it.
    [Fact]
    public async Task A_child_that_has_been_ready_never_gives_up()
    {
        await using var nodes = await PausedNodes.OpenAsync(Minutes(40), Minutes(1_440));
        nodes.Link.Cut(refusing: true);
        await nodes.Link.AttemptAsync(2);
        foreach (var pause in new[] { 40, 80, 160, 320, 640, 1_280, 1_440, 1_440 })
        {
            await nodes.PassPauseAsync(Minutes(pause));
            Assert.Equal(LatticeDatabaseStateEnum.Ready, nodes.Child.State);
        }

        nodes.Link.Refusing = false;
        await nodes.PassPauseAsync(Minutes(1_440));
        await ResumedAsync(nodes.Child, nodes.Link);
    }

    // The next attempt is a day away.
    [Fact]
    public async Task Closing_a_child_that_waits_for_its_next_attempt_ends_at_once_and_ends_the_waits_for_a_position()
    {
        await using var nodes = await PausedNodes.OpenAsync(86_400_000, 86_400_000);
        nodes.Link.Cut(refusing: true);
        await nodes.Link.AttemptAsync(2);
        await nodes.PauseArmedAsync(86_400_000);
        var missed = await InsertAsync(nodes.Master, 2);
        var waiting = nodes.Child.WaitForPositionAsync(missed.Position, ReplicationNodes.BeyondTheBound).AsTask();
        Assert.False(waiting.IsCompleted);

        await nodes.Child.CloseAsync().AsTask().WaitAsync(Bound);

        await Locks.LockWire.ErrorAsync(waiting, LatticeErrorEnum.Unavailable);
        Assert.Equal(0, nodes.Delivery.LiveTimers);
        Assert.Equal(2, nodes.Link.Attempts);
    }

    // The same pauses hold in an open, on the same clock.
    [Fact]
    public async Task An_opening_child_pauses_between_its_attempts_as_its_options_say()
    {
        await using var master = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime() });
        await using var link = ReturningLink.Start(master.ListenUri!);
        link.Refusing = true;
        var delivery = new ControlledTime();
        await using var child = EngineDatabase.Create(ChildOptions(link.Address, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(700)),
            new EngineTestInputs { DeliveryTime = delivery });
        var opening = child.OpenAsync().AsTask();
        await link.AttemptAsync(1);
        foreach (var pause in new[] { 300, 600, 700, 700 })
        {
            await PausedNodes.PassPauseAsync(link, delivery, pause);
        }

        link.Refusing = false;
        await PausedNodes.PassPauseAsync(link, delivery, 700);
        await opening.WaitAsync(Bound);
    }

    private static int Minutes(int minutes) => minutes * 60_000;
}
