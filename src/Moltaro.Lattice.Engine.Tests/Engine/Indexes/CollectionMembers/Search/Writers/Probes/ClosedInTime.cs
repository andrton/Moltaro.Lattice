namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Search.Writers.Probes;

// Closes a node at the end of a probe and fails when it does not close within the bound: a close waits for the reads inside.
internal sealed class ClosedInTime(EngineDatabase node) : IAsyncDisposable
{
    public async ValueTask DisposeAsync() => await node.CloseAsync().AsTask().WaitAsync(TestWait.Bound);
}
