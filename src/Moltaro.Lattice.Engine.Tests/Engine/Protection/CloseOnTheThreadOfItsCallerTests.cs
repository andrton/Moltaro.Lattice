using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Protection;

// What the thread that calls CloseAsync does of the close: all of it when nothing is in progress, and never a wait for a lock
// that another thread holds, as a recovery that its open gave up can.
public sealed class CloseOnTheThreadOfItsCallerTests
{
    private readonly CountingNativeAllocator _allocator = new();

    [Fact]
    public async Task A_close_with_nothing_in_progress_is_complete_when_its_call_returns()
    {
        var database = await OpenAsync();
        await database.Set<StampSchema.Stamp>().InsertAsync(StampSchema.StampOf(1, number: 1));
        var freeing = 0;
        _allocator.HoldLastFree(() => freeing = Environment.CurrentManagedThreadId);
        var calling = Environment.CurrentManagedThreadId;

        var closing = database.CloseAsync();

        Assert.True(closing.IsCompletedSuccessfully, "The close was not complete when its call returned.");
        Assert.Equal(calling, freeing);
        _allocator.ExpectEverythingReturned();
    }

    [Fact]
    public async Task A_close_beside_a_thread_that_holds_the_lock_of_the_writes_returns_at_once_and_completes_when_the_lock_is_free()
    {
        var database = await OpenAsync();
        using var held = new HeldEngineCallback();
        var holding = OwnThread.Run(() =>
        {
            lock (database.Parts!.Writes)
            {
                held.Hold();
            }
        });
        await held.ReachedAsync(holding);

        Task? closing = null;
        var calling = OwnThread.Run(() =>
        {
            closing = database.CloseAsync().AsTask();
        });

        // Before the hold ends by itself.
        await Eventually.HoldsAsync(() => calling.IsCompleted, () => "The call of CloseAsync did not return while another thread held the lock of the writes.",
            Bound / 2);
        Assert.Null(await Eventually.EndsAsync(calling));
        Assert.False(closing!.IsCompleted, "The close ended without the lock of the writes, under which it frees the memory.");
        Assert.False(held.HasContinued, "The lock of the writes was free before the test let it go.");

        held.Release();
        Assert.Null(await Eventually.EndsAsync(closing, "the close of the database"));
        Assert.Null(await Eventually.EndsAsync(holding));
        _allocator.ExpectEverythingReturned();
    }

    private Task<EngineDatabase> OpenAsync() => EngineMaster.OpenAsync(StampSchema.Schema, new EngineTestInputs
    {
        Allocator = _allocator,
        DisableBackgroundMaintenance = true,
    });
}
