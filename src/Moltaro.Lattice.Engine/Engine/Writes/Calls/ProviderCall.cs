using Moltaro.Lattice.Engine.Lifecycle;

namespace Moltaro.Lattice.Engine.Writes.Calls;

// A call to the provider of an instance that is not Ready: the open, the recovery, the first commit and the close of the
// session. It has one end, given by its caller, and no attempt, progress or window as a call of a running master has
// (SessionCall). Nothing here needs a lock: whether the task of the call has completed decides who has its outcome.
internal static class ProviderCall
{
    // Makes the call on a thread of the pool, which the provider may block, and waits until it returns. Once end fires, so does
    // the token of the call, and the caller waits for the rest and no longer: the call given up ends as cancelled, its failure
    // reaches nobody, and late gets a result that still comes. When end has fired before, the call is made with a token that
    // has fired. It is made with the source of its token, for one that fails beside what the provider still does for it.
    public static async Task<T> MakeAsync<T>(Func<CancellationTokenSource, Task<T>> call, CancellationToken end, TimeSpan rest, TimeProvider time,
        Func<T, Task>? late = null)
    {
        // Never disposed: it has no timer and no link, and the provider may use the token of a call given up at any time.
        var token = new CancellationTokenSource();
        if (end.IsCancellationRequested)
        {
            // Nobody has registered on it yet, so this blocks nothing.
            token.Cancel();
        }

        var making = InstanceWorker.Start(() => call(token));
        await ((Task)making).WaitAsync(end).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!making.IsCompleted)
        {
            CallToken.Fire(token);

            // What the caller does now does not run on the thread that ended the wait, which may be the application's.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            await ((Task)making).WaitAsync(rest, time).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (!making.IsCompleted)
        {
            _ = FollowAsync(making, late);
            throw new OperationCanceledException("The provider did not return from a call whose time was over.", end);
        }

        return await making.ConfigureAwait(false);
    }

    private static async Task FollowAsync<T>(Task<T> making, Func<T, Task>? late)
    {
        await ((Task)making).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (late is not null && making.IsCompletedSuccessfully)
        {
            // Not from inside the completion of the call, for which the provider may hold what the next one waits for.
            await InstanceWorker.Start(() => late(making.Result)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
