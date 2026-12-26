using Moltaro.Lattice.Replication;

namespace Moltaro.Lattice.Engine.Lifecycle;

// How a read waits while a child loads its database again (LatticeDatabaseOptions.ReloadReadTimeout): on the thread of its
// caller, holding nothing, until the new load is served, the instance ends or the time of the reload is up. That time is one
// for all its reads, so that threads are blocked for no longer than it, however many reads come. A load that failed
// meanwhile wakes nobody.
internal sealed class ReloadWaits(InstanceLifecycle lifecycle, TimeSpan timeout, TimeProvider time)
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
        while (true)
        {
            // The word first: the reload read after it is the one the word shows, or a later one.
            var state = lifecycle.Read();
            state.ThrowIfEnded();

            if (!state.IsReloading)
            {
                return;
            }

            if (!_reload!.EndsInTime())
            {
                throw new LatticeException(LatticeErrorEnum.Unavailable,
                    $"The child loads its database again from its master, and that has gone on for longer than {nameof(LatticeDatabaseOptions.ReloadReadTimeout)} lets a read wait, {timeout}. Read again once the child is Ready.");
            }
        }
    }

    private sealed class Reload
    {
        private readonly TimeSpan _timeout;

        private readonly TimeProvider _time;

        private readonly long _begun;

        // True once the reload has ended, false once its time was up before that.
        private readonly TaskCompletionSource<bool> _inTime = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Wakes the reads that wait. It can come up to a millisecond early, which a read cannot tell.
        private readonly ITimer _deadline;

        public Reload(TimeSpan timeout, TimeProvider time)
        {
            _timeout = timeout;
            _time = time;
            _begun = time.GetTimestamp();
            _deadline = time.CreateTimer(static inTime => ((TaskCompletionSource<bool>)inTime!).TrySetResult(false), _inTime,
                PeerDeadline.TimerDelay(timeout), Timeout.InfiniteTimeSpan);
        }

        public void End()
        {
            _inTime.TrySetResult(true);
            _deadline.Dispose();
        }

        // Waits, unless the time is up. A read that comes after it looks at the clock: the timer comes on the thread pool, and
        // reads that wait there keep it from coming. With 2,000 reads queued at once and a time of one second, the last was
        // refused after 1.4 to 1.9 s without this look and after 1.0 s with it. The wait for a task tells the pool that
        // this thread is blocked, so that it adds others.
        public bool EndsInTime() => _time.GetElapsedTime(_begun) < _timeout && _inTime.Task.Result;
    }
}
