using System.Diagnostics;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.TestSupport.Diagnostics;
using Xunit;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.TestSupport.Concurrency;

// Waits for what a node does at its own pace: a child may lag behind its master, and a master learns that a
// child has gone only when its connection ends. Where no wait of the engine covers the condition, a test
// waits here, for instance for a child to be at a position without a wait for a position of the engine: the
// condition is read about once a millisecond, outside every lock of the engine, and the test fails with the
// message given when it does not hold within the bound of these tests.
internal static class Eventually
{
    public static Task HoldsAsync(Func<bool> condition, string failure) => HoldsAsync(condition, () => failure);

    // The same, with the message made when the wait fails, so that it can tell what the condition saw last. A test that holds
    // something for the bound of these tests meanwhile gives a shorter one, so that this failure comes first.
    public static async Task HoldsAsync(Func<bool> condition, Func<string> failure, TimeSpan? bound = null)
    {
        var waited = Stopwatch.StartNew();

        while (!condition())
        {
            if (waited.Elapsed > (bound ?? Bound))
            {
                Assert.Fail(failure());
            }

            await Task.Delay(1);
        }
    }

    // The same wait for a condition asked asynchronously, as a query of a store is, every 10 ms, since each
    // ask may cost a query. The bound cancels the token given to the condition, and when the bound ends the wait
    // fails with the message given.
    public static async Task HoldsAsync(Func<CancellationToken, Task<bool>> condition, string failure)
    {
        using var limit = new CancellationTokenSource(Bound);

        try
        {
            while (!await condition(limit.Token))
            {
                await Task.Delay(10, limit.Token);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            Assert.Fail(failure);
        }
    }

    // The child has applied the position: its own position is that one.
    public static Task AtAsync(ILatticeDatabase child, LatticePosition position) =>
        HoldsAsync(() => child.Position.Equals(position), $"The child did not reach the position {position} within the bound.");

    // How the call ended, null for a success. A call that has not ended within the bound fails the test, which names it; a
    // TimeoutException of the call itself is an end like any other. In a cleanup such a failure hides the first one of the test:
    // it is asked there only where nothing else sees the call end.
    public static async Task<Exception?> EndsAsync(Task call, [CallerArgumentExpression(nameof(call))] string name = "")
    {
        await call.WaitAsync(Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        if (!call.IsCompleted)
        {
            Assert.Fail($"The call did not end within the bound of {Bound}: {name}. At the bound: {PoolWatch.Describe()}.");
        }

        return await Record.ExceptionAsync(() => call);
    }
}
