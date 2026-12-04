using Moltaro.Lattice.Measurements.Workload;

namespace Moltaro.Lattice.Measurements.Report;

// The latencies of a timed run, by class. An operation is counted as offered when its stream reaches it,
// before the stream sleeps to its scheduled start, and recorded when it ends with its outcome; its latency
// is the time from its scheduled start to its end, both given as times from the start of the run. A refused
// or uncertain operation stays in the denominator of every percentile with the time it took: a slow or
// failed operation is never discarded. An operation still in flight when the run ends is recorded by EndRun
// as uncertain, with the time from its scheduled start to the end of the run. A percentile is the nearest
// rank: the smallest recorded latency that at least that share of the recorded operations of the class do
// not exceed. Offer, Record and EndRun may be called from any number of threads at once.
internal sealed class LatencyRecorder
{
    // Protects the tickets in flight and the latencies of every class. Offering and recording take it for
    // a few instructions, short against the interval between two operations of a stream, and it is never
    // held across a wait or an operation.
    private readonly Lock _gate = new();

    // The operations in flight by ticket: the class of each, the line of its own kind for a judged read,
    // and its scheduled start.
    private readonly Dictionary<long, (LatencyClassEnum Class, LatencyClassEnum? Kind, TimeSpan Scheduled)> _inFlight;

    private readonly Dictionary<LatencyClassEnum, ClassLatencies> _classes;

    private long _nextTicket;

    // A recorder whose lists grow as operations are recorded.
    public LatencyRecorder()
        : this(new Dictionary<LatencyClassEnum, int>(), 0)
    {
    }

    // A recorder sized for a run: room for the operations of each class given, and for the operations
    // in flight at once, so that no list grows under the lock while the run is timed.
    public LatencyRecorder(IReadOnlyDictionary<LatencyClassEnum, int> expected, int inFlight)
    {
        ArgumentNullException.ThrowIfNull(expected);

        _inFlight = new(inFlight);
        _classes = Enum.GetValues<LatencyClassEnum>().ToDictionary(latencyClass => latencyClass, latencyClass => new ClassLatencies(expected.GetValueOrDefault(latencyClass)));
    }

    // The class a read of the class given is reported in.
    public static LatencyClassEnum ClassOf(ReadClassEnum read) => read switch
    {
        ReadClassEnum.Identifier or ReadClassEnum.ExactIndex => LatencyClassEnum.JudgedReads,
        ReadClassEnum.Range => LatencyClassEnum.RangeReads,
        ReadClassEnum.View => LatencyClassEnum.ViewReads,
        _ => throw new ArgumentOutOfRangeException(nameof(read), read, "No class of the report takes this read."),
    };

    // The class a call of the write trace of the kind given is reported in.
    public static LatencyClassEnum ClassOf(WriteCallKindEnum call) => call switch
    {
        WriteCallKindEnum.UserAssignment or WriteCallKindEnum.SettingSave => LatencyClassEnum.SingleRootWrites,
        WriteCallKindEnum.UserGroupBatch => LatencyClassEnum.Batches,
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, "No class of the report takes this call."),
    };

    // Counts an operation of the class as offered at its scheduled start and returns the ticket by which
    // its end is recorded.
    public long Offer(LatencyClassEnum latencyClass, TimeSpan scheduledStart) => Offer(latencyClass, null, scheduledStart);

    // Counts a read of the class given as offered at its scheduled start, in the class it is reported in
    // and, for a read by identifier or by exact index, on the line of its own kind beside the judged reads
    // as well, and returns the ticket by which its end is recorded in both.
    public long Offer(ReadClassEnum read, TimeSpan scheduledStart)
    {
        LatencyClassEnum? kind = read switch
        {
            ReadClassEnum.Identifier => LatencyClassEnum.IdentifierReads,
            ReadClassEnum.ExactIndex => LatencyClassEnum.ExactIndexReads,
            _ => null,
        };

        return Offer(ClassOf(read), kind, scheduledStart);
    }

    // Records how the operation of the ticket ended, and when.
    public void Record(long ticket, OperationOutcomeEnum outcome, TimeSpan ended)
    {
        lock (_gate)
        {
            if (!_inFlight.Remove(ticket, out var operation))
            {
                throw new ArgumentException($"The ticket {ticket} names no operation in flight.", nameof(ticket));
            }

            Add(operation, outcome, ended);
        }
    }

    // Ends the run at the time given: every operation offered and not yet recorded is recorded as
    // uncertain, its latency the time from its scheduled start to the end of the run.
    public void EndRun(TimeSpan end)
    {
        lock (_gate)
        {
            foreach (var operation in _inFlight.Values)
            {
                Add(operation, OperationOutcomeEnum.Uncertain, end);
            }

            _inFlight.Clear();
        }
    }

    // The figures of the class given; zero counts and zero times for a class nothing was recorded in.
    public LatencySummary Summary(LatencyClassEnum latencyClass)
    {
        lock (_gate)
        {
            return _classes[latencyClass].Summary();
        }
    }

    private long Offer(LatencyClassEnum latencyClass, LatencyClassEnum? kind, TimeSpan scheduledStart)
    {
        lock (_gate)
        {
            var ticket = _nextTicket++;

            _inFlight.Add(ticket, (latencyClass, kind, scheduledStart));
            _classes[latencyClass].Offered++;

            if (kind is { } line)
            {
                _classes[line].Offered++;
            }

            return ticket;
        }
    }

    // Under the lock: records the end of the operation in its class and on the line of its kind.
    private void Add((LatencyClassEnum Class, LatencyClassEnum? Kind, TimeSpan Scheduled) operation, OperationOutcomeEnum outcome, TimeSpan ended)
    {
        _classes[operation.Class].Add(outcome, ended - operation.Scheduled);

        if (operation.Kind is { } line)
        {
            _classes[line].Add(outcome, ended - operation.Scheduled);
        }
    }

    // What one class has recorded. Under the lock of the recorder.
    private sealed class ClassLatencies(int capacity)
    {
        private readonly List<long> _ticks = new(capacity);

        private long _completed;

        private long _refused;

        private long _uncertain;

        public long Offered { get; set; }

        public void Add(OperationOutcomeEnum outcome, TimeSpan latency)
        {
            _ticks.Add(latency.Ticks);

            switch (outcome)
            {
                case OperationOutcomeEnum.Completed:
                    _completed++;
                    break;
                case OperationOutcomeEnum.Refused:
                    _refused++;
                    break;
                default:
                    _uncertain++;
                    break;
            }
        }

        public LatencySummary Summary()
        {
            var sorted = _ticks.ToArray();
            Array.Sort(sorted);

            return new LatencySummary(Offered, _completed, _refused, _uncertain,
                Rank(sorted, 50), Rank(sorted, 95), Rank(sorted, 99), sorted.Length == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(sorted[^1]));
        }

        // The nearest rank: the smallest latency that at least percent of the recorded ones do not exceed.
        private static TimeSpan Rank(long[] sorted, int percent)
        {
            if (sorted.Length == 0)
            {
                return TimeSpan.Zero;
            }

            var rank = (int)(((long)sorted.Length * percent + 99) / 100);

            return TimeSpan.FromTicks(sorted[rank - 1]);
        }
    }
}
