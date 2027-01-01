namespace Moltaro.Lattice.Engine.Writes.Calls;

// The end of the token of one call to the provider, which is given up or about to be. Only such a call costs a thread of its
// own (docs/design/milestone-1-engine-contract.md, "How a failure of the store ends").
internal static class CallToken
{
    // The token has fired when this returns: the next call of the caller may begin only then. That waits for a thread that has
    // started and not for what the provider does at its token.
    public static void Fire(CancellationTokenSource token)
    {
        if (!token.IsCancellationRequested)
        {
            _ = EndAsync(token);
            SpinWait.SpinUntil(() => token.IsCancellationRequested);
        }
    }

    // On a thread of its own, since the provider may block it, as Npgsql does until its cancel request is answered: the pool is
    // the application's too, and gives a new thread only after a while. What a callback throws reaches nobody, also not as an
    // exception that nobody observed.
    private static async Task EndAsync(CancellationTokenSource token)
    {
        Task firing;
        try
        {
            firing = Task.Factory.StartNew(token.Cancel, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (TaskSchedulerException)
        {
            // The system gives no thread, as in a process at its limit of them. The call has to end there too, so the pool runs
            // the callbacks, and the token has fired at once.
            firing = token.CancelAsync();
        }

        await firing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
