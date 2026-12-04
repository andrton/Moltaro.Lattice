using System.Diagnostics;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Node.Reports;
using Moltaro.Lattice.Measurements.Report;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// The scaling of reads with threads, on one MemoryOnly engine that holds the fixture and has settled: the
// read mix in closed loop, each reader issuing its next read when the one before returns, from a
// generator of its own seeded apart, at each number of readers of each round in rotation. A number of
// readers runs for its warm-up and then for its duration; the reads that start after the warm-up and end
// within the duration are counted, and their total over the duration is the figure. A reader that fails
// ends the process, and with it the run.
internal static class ScalingRun
{
    public static async Task<ScalingReport> RunAsync(IReadOnlyList<int> threads, TimeSpan warmUp, TimeSpan duration, int rounds,
        CancellationToken cancellationToken)
    {
        var schema = LatticeSchema.Compile(ReferenceFixture.SchemaJson);

        await using var engine = await EngineSide.LoadAsync(schema, ReferenceFixture.Generate(schema), new EngineTestInputs(), cancellationToken);
        await engine.SettleAsync(cancellationToken);

        var points = new List<ScalingPoint>();

        for (var round = 0; round < rounds; round++)
        {
            foreach (var readers in threads)
            {
                points.Add(new ScalingPoint(round + 1, readers, ReadsPerSecond(engine, readers, warmUp, duration)));
            }
        }

        return new ScalingReport(points);
    }

    private static double ReadsPerSecond(EngineSide engine, int readers, TimeSpan warmUp, TimeSpan duration)
    {
        var counts = new long[readers];
        var end = warmUp + duration;
        var clock = Stopwatch.StartNew();

        var threads = Enumerable.Range(0, readers).Select(reader => new Thread(() =>
        {
            using var reads = ReadMix.Generate(ReferenceFixture.Seed + (ulong)reader).GetEnumerator();
            var counted = 0L;

            while (true)
            {
                var started = clock.Elapsed;

                if (started >= end)
                {
                    break;
                }

                reads.MoveNext();
                engine.Run(reads.Current);

                if (started >= warmUp && clock.Elapsed <= end)
                {
                    counted++;
                }
            }

            counts[reader] = counted;
        })
        {
            Name = $"reader {reader}",
            IsBackground = true,
        }).ToList();

        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());

        return counts.Sum() / duration.TotalSeconds;
    }
}
