using Moltaro.Lattice.Engine;
using Moltaro.Lattice.Measurements.Report;
using Moltaro.Lattice.Measurements.Sides;
using Moltaro.Lattice.Measurements.Workload;
using Moltaro.Lattice.Schema;

namespace Moltaro.Lattice.Measurements.Node.Runs;

// One latency run of the early figure of the gate G2, on one MemoryOnly engine that holds the fixture and
// has settled. Every operation is issued open-loop (OpenLoop) by threads of this process, each stream on
// a thread of its own:
// - the read mix by the reader threads together at the offered rate, each reader at its share, from a
//   generator of its own seeded apart, their schedules staggered so that the readers take turns;
// - the views as a stream of their own at their offered rate, on top of the read mix;
// - the write trace at its cycles a second, the 49 calls of a cycle spread evenly over its share of the
//   second, by the write callers in turn: the call of number n of the whole trace is made by caller n
//   modulo their count. A caller waits for its write on its own thread, which nothing else needs.
// A write whose outcome the engine reports as indeterminate is Uncertain, a write it refuses otherwise is
// Refused; a read refused with ReadLimitExceeded is Refused and the run goes on. Any other failure ends
// the process, and with it the run.
internal static class LatencyRun
{
    // The seed of the first reader; every reader adds its number, and the views take it as it is.
    private const ulong ReadSeed = ReferenceFixture.Seed;

    // How an operation that the engine failed with the code given ended: uncertain when the outcome of a
    // write is indeterminate, refused otherwise.
    public static OperationOutcomeEnum OutcomeOf(LatticeErrorEnum code) =>
        code == LatticeErrorEnum.IndeterminateOutcome ? OperationOutcomeEnum.Uncertain : OperationOutcomeEnum.Refused;

    public static async Task<LatencyRunResult> RunAsync(int readsPerSecond, int readers, int viewsPerSecond, int cyclesPerSecond,
        int callers, TimeSpan warmUp, TimeSpan duration, CancellationToken cancellationToken)
    {
        var schema = LatticeSchema.Compile(ReferenceFixture.SchemaJson);
        var trace = new WriteTrace(schema, ReferenceFixture.Generate(schema));

        await using var engine = await EngineSide.LoadAsync(schema, ReferenceFixture.Generate(schema), new EngineTestInputs(), cancellationToken);
        await engine.SettleAsync(cancellationToken);

        var streamCount = readers + 1 + callers;
        var recorder = new LatencyRecorder(Expected(readsPerSecond, viewsPerSecond, cyclesPerSecond, duration), streamCount);
        var start = TimeSpan.Zero;
        var loop = new OpenLoop(recorder, MonotonicClock.Now(), warmUp, warmUp + duration);
        var readInterval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond * readers / readsPerSecond);
        var callInterval = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / ((long)cyclesPerSecond * WriteTrace.CallsPerCycle));
        var streams = new List<Action>();

        for (var reader = 0; reader < readers; reader++)
        {
            var reads = ReadMix.Generate(ReadSeed + (ulong)reader).GetEnumerator();
            var first = start + TimeSpan.FromTicks(readInterval.Ticks * reader / readers);

            streams.Add(() => loop.Issue(first, readInterval, _ => Read(engine, reads)));
        }

        var views = ReadMix.Views(ReadSeed).GetEnumerator();

        streams.Add(() => loop.Issue(start, TimeSpan.FromTicks(TimeSpan.TicksPerSecond / viewsPerSecond), _ => Read(engine, views)));

        for (var caller = 0; caller < callers; caller++)
        {
            var first = start + TimeSpan.FromTicks(callInterval.Ticks * caller);
            var interval = TimeSpan.FromTicks(callInterval.Ticks * callers);
            var number = caller;

            // The calls of the cycle the caller is in: a caller makes several calls of one cycle.
            var cycle = -1L;
            IReadOnlyList<WriteCall> calls = [];

            streams.Add(() => loop.Issue(first, interval, k =>
            {
                var call = number + k * callers;

                if (call / WriteTrace.CallsPerCycle != cycle)
                {
                    cycle = call / WriteTrace.CallsPerCycle;
                    calls = trace.Cycle(cycle);
                }

                return Write(engine, calls[(int)(call % WriteTrace.CallsPerCycle)], cancellationToken);
            }));
        }

        Run(streams, loop);

        var classes = Enum.GetValues<LatencyClassEnum>().ToDictionary(latencyClass => latencyClass, recorder.Summary);

        return new LatencyRunResult(classes, loop.Overhead(warmUp + duration));
    }

    // The operations of each class the timed part of the run offers at the rates given, with room for the
    // rounding of the schedules, so that the recorder's lists do not grow while the run is timed. The
    // shares of the read mix are those of one of its blocks (ReadMix).
    private static Dictionary<LatencyClassEnum, int> Expected(int readsPerSecond, int viewsPerSecond, int cyclesPerSecond, TimeSpan duration)
    {
        int Of(double perSecond) => (int)Math.Ceiling(perSecond * duration.TotalSeconds * 1.01) + 64;

        double Share(int reads) => (double)readsPerSecond * reads / ReadMix.BlockLength;

        return new Dictionary<LatencyClassEnum, int>
        {
            [LatencyClassEnum.JudgedReads] = Of(Share(ReadMix.IdentifierReads + ReadMix.ExactReads)),
            [LatencyClassEnum.IdentifierReads] = Of(Share(ReadMix.IdentifierReads)),
            [LatencyClassEnum.ExactIndexReads] = Of(Share(ReadMix.ExactReads)),
            [LatencyClassEnum.RangeReads] = Of(Share(ReadMix.RangeReads)),
            [LatencyClassEnum.ViewReads] = Of(viewsPerSecond),
            [LatencyClassEnum.SingleRootWrites] = Of((double)cyclesPerSecond * (WriteTrace.UserAssignments + WriteTrace.SettingSaves)),
            [LatencyClassEnum.Batches] = Of(cyclesPerSecond),
        };
    }

    // Starts every stream on a thread of its own, closes the run at its end, and waits for the streams to
    // stop. A stream that fails ends the process, and with it the run.
    private static void Run(List<Action> streams, OpenLoop loop)
    {
        var threads = streams.Select((stream, number) => new Thread(() => stream())
        {
            Name = $"stream {number}",
            IsBackground = true,
        }).ToList();

        threads.ForEach(thread => thread.Start());
        loop.End();
        threads.ForEach(thread => thread.Join());
    }

    private static (LatencyClassEnum, ReadClassEnum?, Func<OperationOutcomeEnum>) Read(EngineSide engine, IEnumerator<ReadRequest> reads)
    {
        reads.MoveNext();

        var read = reads.Current;

        OperationOutcomeEnum Operation()
        {
            try
            {
                engine.Run(read);
                return OperationOutcomeEnum.Completed;
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.ReadLimitExceeded)
            {
                return OperationOutcomeEnum.Refused;
            }
        }

        return (LatencyRecorder.ClassOf(read.Class), read.Class, Operation);
    }

    private static (LatencyClassEnum, ReadClassEnum?, Func<OperationOutcomeEnum>) Write(EngineSide engine, WriteCall call, CancellationToken cancellationToken)
    {
        // The caller's thread waits for the write: it is a thread of its own that nothing else needs.
        OperationOutcomeEnum Operation()
        {
            try
            {
                engine.WriteAsync(call.Changes, cancellationToken).AsTask().GetAwaiter().GetResult();
                return OperationOutcomeEnum.Completed;
            }
            catch (LatticeException exception)
            {
                return OutcomeOf(exception.Error);
            }
        }

        return (LatencyRecorder.ClassOf(call.Kind), null, Operation);
    }
}
