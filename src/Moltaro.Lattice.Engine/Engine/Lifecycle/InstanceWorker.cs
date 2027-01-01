namespace Moltaro.Lattice.Engine.Lifecycle;

// An instance can outlive the request that opened it. Suppress flow only while queuing its
// workers so they cannot keep the request's ambient values alive. The worker observes close
// in its body because even an immediate close needs the worker to run its cleanup.
internal static class InstanceWorker
{
    public static Task Start(Func<Task> run)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(run);
        }
    }

    // As above, for work with a result.
    public static Task<T> Start<T>(Func<Task<T>> run)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(run);
        }
    }

    // As above, and what the worker does before it first waits is done when this returns.
    public static Task StartHere(Func<Task> run)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return run();
        }
    }
}
