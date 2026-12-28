using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Storage;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// A view callback of the application reads the memory of the old load, so the reload waits for it, for as long as it runs,
// and the child says what it waits for.
public sealed class ViewCallbackOverAReloadTests
{
    private static readonly TimeSpan Timeout = new LatticeDatabaseOptions().ReloadReadTimeout;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reload_waits_for_a_view_callback_without_a_time_limit_and_says_so_while_everything_else_answers(bool byName)
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var child = nodes.Child;
        var reads = new EntryReads(child);
        using var inside = new HeldEngineCallback();
        var viewing = reads.BeginView(byName, inside.Hold);
        await inside.ReachedAsync(viewing);

        await nodes.LoseTooMuchAsync();
        await WaitsForTheCallbackAsync(nodes);
        var reading = reads.Begin("get by class");
        await nodes.WaitingAsync([reading]);
        nodes.PassReadTime(Timeout);
        await ErrorAsync(reading, LatticeErrorEnum.Unavailable);

        // Nothing the application asks meanwhile waits for the callback.
        await ErrorAsync(OwnThread.Run(() => ReloadSchema.WriteNoteAsync(child, 1).GetAwaiter().GetResult()), LatticeErrorEnum.Unavailable);
        await ErrorAsync(child.Locks.AcquireExclusiveAsync(Team).AsTask(), LatticeErrorEnum.Unavailable);
        await OwnThread.Run(() => (child.Schema, child.Set<ReloadSchema.Note>().CreateUpdate(1L), child.CreateWriteBatch())).WaitAsync(Bound);

        nodes.PassReadTime(TimeSpan.FromDays(1));
        await nodes.OtherWorkAsync();
        await WaitsForTheCallbackAsync(nodes);
        Assert.Equal([ReloadStepEnum.Marked], nodes.Steps);
        Assert.False(inside.HasContinued);

        inside.Release();
        Assert.Equal(1, await viewing.WaitAsync(Bound));
        await nodes.ReloadedAsync();
    }

    // The reads are kept from the old data from the moment the reload begins to wait, so the wait takes of their time, and
    // may leave nothing of it for the load itself.
    [Fact]
    public async Task The_wait_of_a_reload_for_a_view_callback_counts_into_the_ReloadReadTimeout()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        using var inside = new HeldEngineCallback();
        var viewing = reads.BeginView(byName: false, inside.Hold);
        await inside.ReachedAsync(viewing);
        using var loading = nodes.HoldAt(ReloadMomentEnum.Loading);
        await nodes.LoseTooMuchAsync();
        await WaitsForTheCallbackAsync(nodes);

        nodes.PassReadTime(Timeout);
        await ReloadingNodes.ExpectRefusedAsync([.. EntryReads.Kinds.Select(reads.Begin)]);
        inside.Release();
        Assert.Equal(1, await viewing.WaitAsync(Bound));
        await nodes.ReachedAsync(ReloadMomentEnum.Loading, loading);
        await ReloadingNodes.ExpectRefusedAsync([.. EntryReads.Kinds.Select(reads.Begin)]);

        loading.Release();
        await nodes.ReloadedAsync();
        await reads.ExpectRoundAsync(2);
    }

    // A callback should not ask the database anything. One that does waits for the reload, which waits for it: the time of the
    // reload ends that, and the reload goes on.
    [Fact]
    public async Task A_view_callback_that_reads_during_a_reload_is_refused_when_the_ReloadReadTimeout_is_up_and_the_reload_goes_on()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var reads = new EntryReads(nodes.Child);
        LatticeErrorEnum? refused = null;
        using var inside = new HeldEngineCallback();
        var viewing = reads.BeginView(byName: false, () =>
        {
            inside.Hold();
            refused = Assert.Throws<LatticeException>(() => reads.Read("get by class")).Error;
        });
        await inside.ReachedAsync(viewing);
        await nodes.LoseTooMuchAsync();
        await WaitsForTheCallbackAsync(nodes);

        await nodes.WaitingAfterAsync(inside, viewing);
        nodes.PassReadTime(Timeout);

        Assert.Equal(1, await viewing.WaitAsync(Bound));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused);
        await nodes.ReloadedAsync();
    }

    // The close ends the reload and those who wait for it at once, and waits for the callback itself, whose memory it frees.
    [Fact]
    public async Task A_child_closed_while_its_reload_waits_for_a_view_callback_reloads_no_more_and_closes_when_the_callback_returns()
    {
        var memory = new CountingNativeAllocator();
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup { Allocator = memory });
        var reads = new EntryReads(nodes.Child);
        using var inside = new HeldEngineCallback();
        var viewing = reads.BeginView(byName: false, inside.Hold);
        await inside.ReachedAsync(viewing);
        await nodes.LoseTooMuchAsync();
        await WaitsForTheCallbackAsync(nodes);
        var reading = reads.Begin("get by class");
        await nodes.WaitingAsync([reading]);

        var closing = nodes.Child.CloseAsync().AsTask();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => reading.WaitAsync(Bound));
        await nodes.OtherWorkAsync();
        Assert.False(closing.IsCompleted, "The close did not wait for the callback.");
        Assert.True(memory.OutstandingBytes > 0);

        inside.Release();
        Assert.Equal(1, await viewing.WaitAsync(Bound));
        await closing.WaitAsync(Bound);
        Assert.Equal([ReloadStepEnum.Marked], nodes.Steps);
        memory.ExpectEverythingReturned();
    }

    private static Task WaitsForTheCallbackAsync(ReloadingNodes nodes) => nodes.UntilAsync(
        () => nodes.Says(LatticeDatabaseStateEnum.Loading, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.ViewCallback),
        () => $"The child does not say that its reload waits for a view callback: {nodes.Describe()}.");
}
