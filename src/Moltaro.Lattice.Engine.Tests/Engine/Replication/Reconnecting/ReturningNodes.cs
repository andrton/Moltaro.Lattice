namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A master, and a child of it behind a link over which it can come back. A class derived from it opens the three as its
// tests need them, and adds what those tests do with them.
internal abstract class ReturningNodes : IAsyncDisposable
{
    public EngineDatabase Master { get; protected set; } = null!;

    public EngineDatabase Child { get; protected set; } = null!;

    public ReturningLink Link { get; protected set; } = null!;

    // The child first and the master last, whichever of them were opened.
    public virtual async ValueTask DisposeAsync()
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

    // Opens the nodes with the function given, and ends those that were opened when it fails.
    protected static async Task<TNodes> OpenAsync<TNodes>(TNodes nodes, Func<TNodes, Task> open)
        where TNodes : ReturningNodes
    {
        try
        {
            await open(nodes);
            return nodes;
        }
        catch
        {
            await nodes.DisposeAsync();
            throw;
        }
    }
}
