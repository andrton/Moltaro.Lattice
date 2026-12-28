namespace Moltaro.Lattice.Engine.Lifecycle;

// How a read waits while a child loads its database again (LatticeDatabaseOptions.ReloadReadTimeout): on the thread of its
// caller, holding nothing, until the new load is served, the instance ends or the time of the reload is up. That time is one
// for all its reads, so that threads are blocked for no longer than it, however many reads come. A load that failed
// meanwhile wakes nobody; what is known of its failure goes with each refusal.
internal sealed class ReloadWaits(InstanceLifecycle lifecycle, TimeSpan timeout, TimeProvider time, Func<Exception?> loadFailure)
{
    // The reload in progress or the last one, made before a read can find its mark. Null on an instance that has had none.
    private volatile Reload? _reload;

    // A reload begins, before the word of the lifecycle says so. Its time counts from here, over all its loads.
    public void Begin() => _reload = new Reload(timeout, time);

    // Once the word of the lifecycle says that the new load is served or that the instance has ended.
    public void End() => _reload?.End();

    // Returns once no reload is in progress. Unavailable when the time of the reload is up before, or once faulted;
    // ObjectDisposedException after the close.
    public void Wait()
    {
        Reload? timedOut = null;

        while (true)
        {
            // The word first: the reload read after it is the one the word shows, or a later one.
            var state = lifecycle.Read();
            state.ThrowIfEnded();

            if (!state.IsReloading)
            {
                return;
            }

            var reload = _reload!;

            // Only after another look at the word: the child is Ready before it wakes the reads.
            if (reload == timedOut)
            {
                throw new LatticeException(LatticeErrorEnum.Unavailable,
                    $"The child loads its database again from its master, and that has gone on for longer than {nameof(LatticeDatabaseOptions.ReloadReadTimeout)} lets a read wait, {timeout}. Read again once the child is Ready.", loadFailure());
            }

            if (!reload.EndsInTime())
            {
                timedOut = reload;
            }
        }
    }

    private sealed class Reload(TimeSpan timeout, TimeProvider time)
    {
        private readonly long _begun = time.GetTimestamp();

        private readonly TaskCompletionSource _ended = new();

        public void End() => _ended.TrySetResult();

        // Each read ends its own wait: a timer would come on the thread pool, whose threads the reads can hold, every one of
        // them. The wait for a task tells the pool that this thread is blocked, so that it adds others where it may.
        public bool EndsInTime()
        {
            while (true)
            {
                // The clock first: a reload that has not ended after this look did not end in time.
                var left = timeout - time.GetElapsedTime(_begun);

                if (_ended.Task.IsCompleted)
                {
                    return true;
                }

                if (left <= TimeSpan.Zero)
                {
                    return false;
                }

                // Whole milliseconds, rounded up: a wait of none would spin until the time is up.
                _ended.Task.Wait((int)Math.Ceiling(left.TotalMilliseconds));
            }
        }
    }
}
