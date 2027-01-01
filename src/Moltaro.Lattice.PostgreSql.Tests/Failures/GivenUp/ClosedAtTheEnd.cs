using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Concurrency;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp;

// The cleanup of a master whose path went silent. The path first: a master that still waits for it would not end. The test has
// asked how the close ended, unless it failed before, and that failure is the one to show.
internal sealed class ClosedAtTheEnd(NetworkProxy proxy, EngineDatabase master) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        // A part that the play did not reach would silence this close, which nothing then ends.
        proxy.SilenceAtReply(0);
        proxy.CutSilent();
        proxy.Restore();
        await master.CloseAsync().AsTask().WaitAsync(TestWait.Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
