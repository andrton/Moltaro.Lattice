using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// Readers by key on threads of their own, from its making to its Dispose, that time every read and keep the longest: a read
// that waits for a load is one of many, which a sample would miss.
internal sealed class WaitingReaders : IDisposable
{
    private readonly List<Thread> _threads = [];

    // Of each reader since they were taken last, in the ticks of Stopwatch.
    private readonly long[] _longest;

    private volatile bool _isStopping;

    public WaitingReaders(ILatticeDatabase database, long[] keys, int readers)
    {
        var users = database.Set<FixtureUser>();
        _longest = new long[readers];

        for (var reader = 0; reader < readers; reader++)
        {
            var index = reader;
            _threads.Add(new Thread(() => Read(users, keys, index))
            {
                IsBackground = true,
                Name = $"Reader {index}",
            });
        }

        _threads.ForEach(thread => thread.Start());
    }

    // The longest read that ended since the last call.
    public TimeSpan TakeLongest()
    {
        var longest = 0L;

        for (var reader = 0; reader < _longest.Length; reader++)
        {
            longest = Math.Max(longest, Interlocked.Exchange(ref _longest[reader], 0));
        }

        return Stopwatch.GetElapsedTime(0, longest);
    }

    public void Dispose()
    {
        _isStopping = true;
        _threads.ForEach(thread => thread.Join());
    }

    private void Read(ILatticeSet<FixtureUser> users, long[] keys, int reader)
    {
        var index = reader * (keys.Length / _longest.Length);

        while (!_isStopping)
        {
            var before = Stopwatch.GetTimestamp();

            if (users.Get(keys[index]) is null)
            {
                throw new InvalidOperationException($"The user {keys[index]} was not found.");
            }

            var time = Stopwatch.GetTimestamp() - before;

            if (time > Volatile.Read(ref _longest[reader]))
            {
                Volatile.Write(ref _longest[reader], time);
            }

            index = index + 1 == keys.Length ? 0 : index + 1;
        }
    }
}
