using Moltaro.Lattice.Engine.Child.Following;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;

// Stops a child that loads again at some of the steps between the end of its base and its first confirmation, each time for a
// moment up to the longest given, which is to be more than its master waits for a child that follows.
internal sealed class LoadPauses(Random random, TimeSpan longest)
{
    // One step in so many stops.
    private const int StopsOneIn = 4;

    private readonly Lock _gate = new();

    private int _count;

    private volatile bool _isLoading;

    public int Count => Volatile.Read(ref _count);

    public void Reach(ReloadStepEnum step)
    {
        if (step is ReloadStepEnum.Freed)
        {
            _isLoading = true;
        }
        else if (step is ReloadStepEnum.CaughtUp or ReloadStepEnum.Published)
        {
            Stop();
        }
    }

    // Before the child applies a change or sends anything.
    public void Step()
    {
        if (_isLoading)
        {
            Stop();
        }
    }

    public void BeforeFollowing()
    {
        if (_isLoading)
        {
            Stop();
            _isLoading = false;
        }
    }

    private void Stop()
    {
        TimeSpan time;
        lock (_gate)
        {
            if (random.Next(StopsOneIn) != 0)
            {
                return;
            }

            time = random.NextDouble() * longest;
        }

        Interlocked.Increment(ref _count);
        Thread.Sleep(time);
    }
}
