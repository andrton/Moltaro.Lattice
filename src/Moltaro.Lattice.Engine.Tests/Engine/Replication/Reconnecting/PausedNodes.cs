using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A master that holds piece 1, and a child of it behind a link, whose pauses run on a clock of the test.
internal sealed class PausedNodes : IAsyncDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(1);

    public EngineDatabase Master { get; private set; } = null!;

    public EngineDatabase Child { get; private set; } = null!;

    public ReturningLink Link { get; private set; } = null!;

    public ControlledTime Delivery { get; } = new();

    public static async Task<PausedNodes> OpenAsync(int shortest, int longest)
    {
        var nodes = new PausedNodes();
        try
        {
            nodes.Master = await OpenMasterAsync();
            await InsertAsync(nodes.Master, 1);
            nodes.Link = ReturningLink.Start(nodes.Master.ListenUri!);
            nodes.Child = await ReplicationNodes.OpenChildAsync(
                ChildOptions(nodes.Link.Address, TimeSpan.FromMilliseconds(shortest), TimeSpan.FromMilliseconds(longest)),
                new EngineTestInputs { DeliveryTime = nodes.Delivery });
            return nodes;
        }
        catch
        {
            await nodes.DisposeAsync();
            throw;
        }
    }

    public Task PauseArmedAsync(int milliseconds) => PauseArmedAsync(Delivery, milliseconds);

    public Task PassPauseAsync(int milliseconds) => PassPauseAsync(Link, Delivery, milliseconds);

    // The child pauses for exactly the time given, and then makes one attempt.
    public static async Task PassPauseAsync(ReturningLink link, ControlledTime delivery, int milliseconds)
    {
        await PauseArmedAsync(delivery, milliseconds);
        var attempts = link.Attempts;
        delivery.Advance(TimeSpan.FromMilliseconds(milliseconds) - Tick);
        delivery.DeliverDueTimers();
        Assert.True(delivery.HasTimerDueIn(Tick), "The child ended its pause early.");
        Assert.Equal(attempts, link.Attempts);
        delivery.Advance(Tick);
        delivery.DeliverDueTimers();
        await link.AttemptAsync(attempts + 1);
        Assert.Equal(attempts + 1, link.Attempts);
    }

    public async ValueTask DisposeAsync()
    {
        if (Child is not null)
        {
            await Child.DisposeAsync();
        }

        if (Link is not null)
        {
            await Link.DisposeAsync();
        }

        if (Master is not null)
        {
            await Master.DisposeAsync();
        }
    }

    private static Task PauseArmedAsync(ControlledTime delivery, int milliseconds) =>
        Eventually.HoldsAsync(() => delivery.HasTimerDueIn(TimeSpan.FromMilliseconds(milliseconds)),
            $"The child does not pause for {milliseconds} ms before its next attempt.");
}
