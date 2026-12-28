namespace Moltaro.Lattice.TestSupport.Concurrency;

// Runs what holds its thread on a thread of its own rather than on one of the pool: a loop of a test whose every
// await completes at once, or a read of the output of a process, which on Windows blocks until something comes.
// The pool starts with a thread for each processor, 4 on a runner of the CI. Once all are held it adds one only
// after seconds while the machine is busy, and until then no timer, socket or continuation of the tests beside runs:
// a healthy child gives no sign of life. A loop given here is not async, since it would go on on the pool after its
// first wait: it waits by blocking its own thread (Wait).
internal static class OwnThread
{
    public static Task Run(Action loop) =>
        Task.Factory.StartNew(loop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public static Task<T> Run<T>(Func<T> loop) =>
        Task.Factory.StartNew(loop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // One operation whose call may hold its thread. As with Task.Run, the task returned is that of the operation, so
    // that who awaits it sees its end and its failure and not only the return of the call.
    public static Task Run(Func<Task> begin) => Run<Task>(begin).Unwrap();

    public static Task<T> Run<T>(Func<Task<T>> begin) => Run<Task<T>>(begin).Unwrap();

    // The result of an operation inside such a loop: at once when it has completed, otherwise once it
    // completes, with this thread blocked meanwhile. A failure of the operation is thrown as it is.
    public static T Wait<T>(ValueTask<T> operation) =>
        operation.IsCompletedSuccessfully ? operation.Result : operation.AsTask().GetAwaiter().GetResult();

    // The same for an operation without a result, such as a wait for a position.
    public static void Wait(ValueTask operation)
    {
        if (!operation.IsCompletedSuccessfully)
        {
            operation.AsTask().GetAwaiter().GetResult();
        }
    }
}
