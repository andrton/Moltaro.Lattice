using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp.StalledMaster;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.GivenUp;

// A call that still waits for a thread of the pool when its attempt ends, as on a machine that is out of them, is given up
// before it began. The provider never sees it, so what it was lent can go back at once.
public sealed class CallNeverMadeTests
{
    private const int Data = 256 * 1024;

    // Less than the entry of a write with that data, and more than what else a write charges or gives back.
    private const int Entry = Data / 2;

    [Fact]
    public async Task A_commit_whose_attempt_ends_before_its_call_has_begun_is_never_made_and_its_group_is_sent_again_and_published_once()
    {
        using var held = new HeldEngineCallback();
        Action? next = null;
        await using var stalled = await OpenAsync(beforeStoreCall: () => Interlocked.Exchange(ref next, null)?.Invoke());
        await stalled.Insert(1).WaitAsync(Bound);
        Volatile.Write(ref next, held.Hold);
        var write = stalled.Insert(2, data: Data);
        await held.ReachedAsync(write);
        var charged = stalled.Master.Budget.Charged;

        // The second send makes its call, while the first one still waits for its thread.
        stalled.Move(Attempt);
        Assert.Equal(2UL, (await stalled.ResultAsync(write)).Position.Sequence);
        Assert.False(held.HasContinued, "The first call did not wait for its thread until the group was published.");
        Assert.Equal(1, stalled.Provider.Confirmations);
        Assert.Empty(stalled.Provider.Lookups);

        await Eventually.HoldsAsync(() => stalled.Master.Budget.Charged <= charged - Entry,
            () => $"The master holds {stalled.Master.Budget.Charged} bytes after {charged}: the entry of the call that was never made is not back.");
        var left = stalled.Master.Budget.Charged;

        held.Release();
        await Eventually.HoldsAsync(() => held.HasContinued, "The first call did not have its thread.");
        await stalled.GoesOnAsync(3, position: 3);
        Assert.Single(stalled.Provider.Commits, ids => ids.Contains(stalled.Ids[1]));
        Assert.True(stalled.Master.Budget.Charged >= left - Entry, "What the call was lent went back a second time.");
        Assert.Equal(0, stalled.Provider.CallsOut);
    }
}
