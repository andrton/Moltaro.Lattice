namespace Moltaro.Lattice.Engine.Lifecycle;

// The end of an instance, by a fault, by its close or by one after the other: runs their steps, each whatever became of the
// one before, and keeps the first failure, which the close reports.
internal sealed class InstanceEnd
{
    private Exception? _failure;

    public Exception? Failure => _failure;

    // Runs the steps in their order. A step is given what it works on and captures nothing, so only its first run makes a
    // delegate: a fault can come of a want of memory.
    public void Run<T>(T part, params ReadOnlySpan<Action<T>> steps)
    {
        foreach (var step in steps)
        {
            try
            {
                step(part);
            }
            catch (Exception exception)
            {
                Keep(exception);
            }
        }
    }

    // Runs one step that may have to be waited for. One that gives no task is done when it returns.
    public async Task RunAsync<T>(T part, Func<T, Task?> step)
    {
        try
        {
            await (step(part) ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Keep(exception);
        }
    }

    // Keeps the failure, unless there is none or one came before it.
    public void Keep(Exception? failure) => Interlocked.CompareExchange(ref _failure, failure, null);
}
