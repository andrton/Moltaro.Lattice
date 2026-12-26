using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Lifecycle;

// How a read waits while a child loads its database again (LatticeDatabaseOptions.ReloadReadTimeout): on the thread of its
// caller, holding nothing, until the new load is served, the instance ends or its own time is up. A load that failed
// meanwhile wakes nobody.
internal sealed class ReloadWaits(InstanceLifecycle lifecycle, TimeSpan timeout, TimeProvider time)
{
    // Completes when the reload is over. Each reload has its own, made before a read can find its mark.
    private volatile TaskCompletionSource _over = Made();

    public void Begin() => _over = Made();

    // Once the word of the lifecycle says that the new load is served or that the instance has ended.
    public void End() => _over.TrySetResult();

    // The one wait of a read that has not begun.
    public void Wait()
    {
        if (lifecycle.Read().IsReloading)
        {
            Wait(Start());
        }
    }

    // For a read that may have to wait more than once: the moment from which all its waits count.
    public long Start() => time.GetTimestamp();

    // Returns once no reload is in progress. Unavailable when the time of the read is up before, or once faulted;
    // ObjectDisposedException after the close.
    public void Wait(long started)
    {
        while (true)
        {
            // The word first: the signal read after it is that of the reload the word shows, or of a later one.
            var state = lifecycle.Read();
            state.ThrowIfEnded();

            if (!state.IsReloading)
            {
                return;
            }

            var left = timeout - time.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                throw new LatticeException(LatticeErrorEnum.Unavailable,
                    $"The child loads its database again from its master, and the read has waited for it as long as {nameof(LatticeDatabaseOptions.ReloadReadTimeout)} allows, {timeout}.");
            }

            WaitFor(_over.Task, left);
        }
    }

    // Task.Wait tells the thread pool that this thread is blocked, so that the pool adds others to run the reload.
    private void WaitFor(Task over, TimeSpan left)
    {
        using var deadline = new CancellationTokenSource(PeerDeadline.TimerDelay(left), time);

        try
        {
            over.Wait(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            // The caller reads the clock.
        }
    }

    private static TaskCompletionSource Made() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
