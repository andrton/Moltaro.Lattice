namespace Moltaro.Lattice.Engine.Lifecycle;

// Work that goes on to its own end when its caller stops waiting for it.
internal static class AbandonableTask
{
    // The result of the work, or OperationCanceledException once the token ends the wait. A failure of work its caller
    // has left is observed here, and would reach TaskScheduler.UnobservedTaskException otherwise.
    public static Task<T> WaitOrLeaveAsync<T>(this Task<T> work, CancellationToken cancellationToken)
    {
        _ = work.ContinueWith(static ended => _ = ended.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return work.WaitAsync(cancellationToken);
    }
}
