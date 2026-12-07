using Moltaro.Lattice.Engine.Protection;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// The scope of an operation counted by the barrier of the close (CloseBarrier.Scope): only a scope that
// counted an operation leaves the barrier when it is disposed. The default scope, and the one a refused
// entry gives, leave nothing, so that disposing them cannot end the wait of the close for an operation
// still in progress.
public sealed class CloseBarrierScopeTests
{
    [Fact]
    public void A_default_scope_leaves_nothing_and_the_close_still_waits_for_the_counted_operation()
    {
        var barrier = new CloseBarrier(new object());
        var counted = barrier.Enter();
        var drained = barrier.Close();

        default(CloseBarrier.Scope).Dispose();

        Assert.False(drained.IsCompleted);

        counted.Dispose();

        Assert.True(drained.IsCompletedSuccessfully);
    }

    [Fact]
    public void An_entry_refused_after_the_close_counts_nothing_and_its_scope_leaves_nothing()
    {
        var barrier = new CloseBarrier(new object());
        var counted = barrier.Enter();
        var drained = barrier.Close();

        Assert.False(barrier.TryEnter(out var refused));
        refused.Dispose();

        Assert.False(drained.IsCompleted);

        counted.Dispose();

        Assert.True(drained.IsCompletedSuccessfully);
    }
}
