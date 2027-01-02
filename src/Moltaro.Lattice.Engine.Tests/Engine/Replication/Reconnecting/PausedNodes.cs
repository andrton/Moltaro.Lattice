using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.ControlledTime;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A master that holds piece 1, and a child of it behind a link, whose pauses run on a clock of the test.
internal sealed class PausedNodes : ReturningNodes
{
    public ControlledTime Delivery { get; } = new();

    // The clock of the reads that wait while the child loads its database again: they keep their time while the pauses pass.
    public ControlledTime ReadTime { get; } = new();

    public static Task<PausedNodes> OpenAsync(int shortest, int longest) => OpenAsync(new PausedNodes(), async nodes =>
    {
        nodes.Master = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime() });
        await InsertAsync(nodes.Master, 1);
        nodes.Link = ReturningLink.Start(nodes.Master.ListenUri!);
        nodes.Child = await ReplicationNodes.OpenChildAsync(
            ChildOptions(nodes.Link.Address, TimeSpan.FromMilliseconds(shortest), TimeSpan.FromMilliseconds(longest)),
            new EngineTestInputs { DeliveryTime = nodes.Delivery, ReloadReadTime = nodes.ReadTime });
    });

    public void Pass(TimeSpan time)
    {
        Delivery.Advance(time);
        Delivery.DeliverDueTimers();
    }

    // The child loses its master, which stays away, and makes no attempt before the pause given.
    public async Task LoseAsync(int nextPause)
    {
        var attempts = Link.Attempts;
        Link.Cut(refusing: true);
        await PauseArmedAsync(nextPause);
        Assert.Equal(attempts, Link.Attempts);
    }

    public Task PauseArmedAsync(int milliseconds) => PauseArmedAsync(Delivery, milliseconds);

    public Task PassPauseAsync(int milliseconds) => PassPauseAsync(Link, Delivery, milliseconds);

    // The child pauses for exactly the time given, and then makes one attempt.
    public static async Task PassPauseAsync(ReturningLink link, ControlledTime delivery, int milliseconds)
    {
        var pause = TimeSpan.FromMilliseconds(milliseconds);
        await PauseArmedAsync(delivery, milliseconds);
        var attempts = link.Attempts;
        await delivery.AdvanceOnceArmedAsync(pause, pause - Tick);
        Assert.True(delivery.HasTimerDueIn(Tick), "The child ended its pause early.");
        Assert.Equal(attempts, link.Attempts);
        await delivery.AdvanceOnceArmedAsync(Tick, Tick);
        await link.AttemptAsync(attempts + 1);
        Assert.Equal(attempts + 1, link.Attempts);
    }

    public static Task PauseArmedAsync(ControlledTime delivery, int milliseconds) =>
        Eventually.HoldsAsync(() => delivery.HasTimerDueIn(TimeSpan.FromMilliseconds(milliseconds)),
            $"The child does not pause for {milliseconds} ms before its next attempt.");
}
