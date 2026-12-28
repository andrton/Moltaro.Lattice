namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;

// The time of the machine, and how many timers of it have been made and not disposed.
internal sealed class CountedTime : TimeProvider
{
    private int _liveTimers;

    public int LiveTimers => Volatile.Read(ref _liveTimers);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Interlocked.Increment(ref _liveTimers);
        return new Counted(this, System.CreateTimer(callback, state, dueTime, period));
    }

    private sealed class Counted(CountedTime owner, ITimer timer) : ITimer
    {
        private bool _isDisposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);

        public void Dispose()
        {
            timer.Dispose();
            NoteDisposed();
        }

        public async ValueTask DisposeAsync()
        {
            await timer.DisposeAsync();
            NoteDisposed();
        }

        private void NoteDisposed()
        {
            if (!Interlocked.Exchange(ref _isDisposed, true))
            {
                Interlocked.Decrement(ref owner._liveTimers);
            }
        }
    }
}
