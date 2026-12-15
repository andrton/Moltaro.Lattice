using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Turns;

// A child of the tests of turns, with the open timeout given (beyond the bound by default). It reaches its
// master through a relay that records the frames the master sends (FrameRelay), and the relay through a
// link that holds a load in its middle (HeldLink), so that a test decides when its load goes on. The link
// accepts one connection: a child whose connection ended cannot reach its master again.
internal sealed class TurnChild : IAsyncDisposable
{
    private readonly HeldLink _link;

    private readonly FrameRelay _relay;

    private TurnChild(HeldLink link, FrameRelay relay, EngineDatabase child)
    {
        _link = link;
        _relay = relay;
        Child = child;
        Opening = child.OpenAsync().AsTask();
    }

    public EngineDatabase Child { get; }

    // The open of the child, which completes when it is Ready.
    public Task Opening { get; }

    // Every frame the master sent this child so far.
    public IReadOnlyList<WireFrame> FromMaster => _relay.FromMaster;

    public bool Replied => FromMaster.Any(frame => frame.Kind == FrameKindEnum.HelloReply);

    public int WaitingFrames => FromMaster.Count(frame => frame.Kind == FrameKindEnum.Waiting);

    public static TurnChild Start(EngineDatabase master, EngineTestInputs? inputs = null, TimeSpan? openTimeout = null)
    {
        var link = HeldLink.Start(master.ListenUri!);
        var relay = FrameRelay.Start(link.Address);
        var options = ReplicationNodes.ChildOptions(relay.Address, openTimeout ?? ReplicationNodes.BeyondTheBound);

        return new TurnChild(link, relay, EngineDatabase.Create(options, inputs ?? new EngineTestInputs()));
    }

    // Completes once the link holds the load of the child in its middle.
    public Task LoadingAsync() => _link.HeldAsync();

    // Ends the connection of the child with a reset on both sides, as the network does when it fails.
    public void Cut() => _link.Cut();

    // Lets the rest of the load through and returns once the child is Ready.
    public Task ReleaseAsync()
    {
        _link.Release();
        return BoundedWait.ForAsync(Opening, "The open of the child");
    }

    public async ValueTask DisposeAsync()
    {
        await Child.DisposeAsync();
        await _relay.DisposeAsync();
        await _link.DisposeAsync();
    }
}
