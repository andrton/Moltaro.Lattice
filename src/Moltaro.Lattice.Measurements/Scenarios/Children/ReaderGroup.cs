using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Measurements.Fixture;
using Moltaro.Lattice.Measurements.Scenarios.Timing;

namespace Moltaro.Lattice.Measurements.Scenarios.Children;

// Readers by key on threads of their own, from its making to Stop, every 64th read timed.
internal sealed class ReaderGroup : IDisposable
{
    public const int TimedEvery = 64;

    // In units of 100 ns (TimeSpan ticks) on every platform, up to 100 ms; a slower read counts at the
    // bound, which the line then shows as at least that.
    private const int MostTicks = 1_000_000;

    private readonly List<Thread> _threads = [];

    private readonly long[] _reads;

    private readonly int[][] _times;

    private readonly long _started = Stopwatch.GetTimestamp();

    private volatile bool _stopping;

    private string? _result;

    public ReaderGroup(ILatticeSet<FixtureUser> users, long[] keys, int readers)
    {
        _reads = new long[readers];
        _times = new int[readers][];

        for (var reader = 0; reader < readers; reader++)
        {
            var index = reader;

            _times[index] = new int[MostTicks + 1];
            _threads.Add(new Thread(() => Read(users, keys, index))
            {
                IsBackground = true,
                Name = $"Reader {index}",
            });
        }

        foreach (var thread in _threads)
        {
            thread.Start();
        }
    }

    // Stops the readers and returns their line: reads a second, p50 and p99 of a read.
    public string Stop()
    {
        if (_result is not null)
        {
            return _result;
        }

        _stopping = true;

        foreach (var thread in _threads)
        {
            thread.Join();
        }

        var elapsed = Stopwatch.GetElapsedTime(_started).TotalSeconds;
        var merged = new long[MostTicks + 1];

        foreach (var histogram in _times)
        {
            for (var ticks = 0; ticks < merged.Length; ticks++)
            {
                merged[ticks] += histogram[ticks];
            }
        }

        _result = $"{ReadSeries.Number((long)Math.Round(_reads.Sum() / elapsed))} reads/s, read p50 {Microseconds(Percentile(merged, 0.50))}, p99 {Microseconds(Percentile(merged, 0.99))}";

        return _result;
    }

    public void Dispose() => Stop();

    private static long Percentile(long[] histogram, double fraction)
    {
        var rank = Math.Max(1, (long)Math.Ceiling(fraction * histogram.Sum()));
        var seen = 0L;

        for (var ticks = 0; ticks < histogram.Length; ticks++)
        {
            seen += histogram[ticks];

            if (seen >= rank)
            {
                return ticks;
            }
        }

        return 0;
    }

    private static string Microseconds(long ticks) => (ticks == MostTicks ? "at least " : "") +
        $"{(ticks / 10.0).ToString("F2", CultureInfo.InvariantCulture)} µs";

    private void Read(ILatticeSet<FixtureUser> users, long[] keys, int reader)
    {
        var index = reader * (keys.Length / _reads.Length);
        var times = _times[reader];
        var reads = 0L;

        while (!_stopping)
        {
            var timed = reads % TimedEvery == 0;
            var before = timed ? Stopwatch.GetTimestamp() : 0;

            if (users.Get(keys[index]) is null)
            {
                throw new InvalidOperationException($"The user {keys[index]} was not found.");
            }

            if (timed)
            {
                times[Math.Min(Stopwatch.GetElapsedTime(before).Ticks, MostTicks)]++;
            }

            reads++;
            index = index + 1 == keys.Length ? 0 : index + 1;
        }

        _reads[reader] = reads;
    }
}
