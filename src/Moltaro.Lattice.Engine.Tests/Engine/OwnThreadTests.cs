using Moltaro.Lattice.TestSupport.Concurrency;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine;

public sealed class OwnThreadTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_operation_begun_on_an_own_thread_that_fails_after_its_first_wait_fails_what_the_test_awaits(bool withResult, bool asValueTask)
    {
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task begun = (withResult, asValueTask) switch
        {
            (false, false) => OwnThread.Run(() => WriteAsync(wait.Task)),
            (false, true) => OwnThread.Run(() => new ValueTask(WriteAsync(wait.Task))),
            (true, false) => OwnThread.Run(() => ReadAsync(wait.Task)),
            (true, true) => OwnThread.Run(() => new ValueTask<int>(ReadAsync(wait.Task))),
        };

        wait.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => begun.WaitAsync(Bound));
    }

    private static async Task WriteAsync(Task wait)
    {
        await wait;
        throw new InvalidOperationException("The write failed after its wait.");
    }

    private static async Task<int> ReadAsync(Task wait)
    {
        await WriteAsync(wait);
        return 0;
    }
}
