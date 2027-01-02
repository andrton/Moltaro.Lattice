namespace Moltaro.Lattice.Engine.Lifecycle;

// Work that goes on to its own end when its caller stops waiting for it.
internal static class AbandonableTask
{
    // The result of the work, or OperationCanceledException once the token ends the wait.
    public static Task<T> WaitOrLeaveAsync<T>(this Task<T> work, CancellationToken cancellationToken)
    {
        work.ObserveFailure();

        return work.WaitAsync(cancellationToken);
    }

    // For work that perhaps nobody waits for: its failure would reach TaskScheduler.UnobservedTaskException otherwise.
    public static void ObserveFailure(this Task work) =>
        _ = work.ContinueWith(static ended => _ = ended.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
