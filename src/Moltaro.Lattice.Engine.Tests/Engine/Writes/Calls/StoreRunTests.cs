using System.Diagnostics;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Engine.Writes.Calls;

namespace Moltaro.Lattice.Engine.Tests.Engine.Writes.Calls;

// The run of the writes by itself. Its owner stands for the coordinator of a master, which reaches the whole database.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class StoreRunTests
{
    // A provider can block the thread long after the master has closed. As in a master that has run for a while: the runtime
    // has then optimized the start of a run into one method, which can keep on the stack what the start has left there.
    [Fact]
    public async Task A_call_that_blocks_the_thread_of_its_run_keeps_nothing_of_the_owner_of_a_run_that_has_ended()
    {
        await BeginRunsUntilOptimizedAsync();
        using var held = new HeldEngineCallback();
        var call = new Call(held.Hold);
        var owner = Begin(call);
        await held.ReachedAsync();
        call.GiveUp();

        for (var collection = 0; collection < 10 && owner.IsAlive; collection++)
        {
            GC.Collect();
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        Assert.False(owner.IsAlive, "The blocked thread, or the call, still holds the owner of the run.");
        Assert.False(held.HasContinued, "The call did not block its thread for as long as the test looked.");
    }

    // The runtime optimizes a method after some 30 calls and a pause of 100 ms, twice, the second time with the profile of the
    // first, and gives no sign of it.
    private static async Task BeginRunsUntilOptimizedAsync()
    {
        var started = Stopwatch.StartNew();
        while (started.Elapsed < TimeSpan.FromSeconds(1.5))
        {
            var call = new Call(static () => { });
            Begin(call);
            await call.Outcome.WaitAsync(TestWait.Bound);
        }
    }

    // Not inlined, so that no frame of the test keeps the owner.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Begin(Call call)
    {
        var owner = new Owner(call);
        StoreRun.Begin(owner.RunAsync);
        return new WeakReference(owner);
    }

    private sealed class Owner(Call call)
    {
        public async Task RunAsync(StoreRun run)
        {
            run.Start(call);
            await call.Outcome;
        }
    }

    // As a call to the store: the run waits for its outcome, which it has when the call ends or is given up.
    private sealed class Call(Action make) : IThreadPoolWorkItem
    {
        private readonly TaskCompletionSource _outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Outcome => _outcome.Task;

        public void Execute()
        {
            make();
            GiveUp();
        }

        public void GiveUp() => _outcome.TrySetResult();
    }
}
