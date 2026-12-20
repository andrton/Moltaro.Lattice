using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.TestSupport.Options;

namespace Moltaro.Lattice.Measurements.Scenarios.Remote;

// A child in a process of its own that forwards as much as it can, for the scenario forwarding-held: 64
// callers that replace small blobs of their own, one that looks up the outcome of its first write over and
// over, and one that cancels each of its replaces 5 ms after submitting it. Its SlowPeerTimeout of 10 s
// outlasts the hold of the scenario, so that it stays connected. The process writes "ready" once its
// callers run; each line of its input ends a phase, which it answers with one line of what its callers met
// in it (Phase); the end of its input stops the callers and the process.
internal sealed class SaturatingForwarder : IDisposable
{
    public const string Mode = "remote-saturating-forwarder";

    public const int Callers = 64;

    public static readonly TimeSpan SlowPeerTimeout = TimeSpan.FromSeconds(10);

    // The blobs of one caller: each process and caller replaces blobs no other one replaces, within the
    // 1,000 small blobs for four processes.
    private const int BlobsPerCaller = 3;

    private static readonly TimeSpan CancelAfter = TimeSpan.FromMilliseconds(5);

    private readonly Process _process;

    private SaturatingForwarder(Process process)
    {
        _process = process;
    }

    // Starts the process and returns once its callers run.
    public static SaturatingForwarder Start(Uri masterUri, int index)
    {
        var start = ProgramProcess.StartInfo(Mode, masterUri.ToString(), index.ToString(CultureInfo.InvariantCulture));
        var process = Process.Start(start) ?? throw new InvalidOperationException("The process of a saturating forwarder did not start.");

        if (process.StandardOutput.ReadLine() != "ready")
        {
            process.Kill();
            throw new InvalidOperationException("The saturating forwarder did not become Ready.");
        }

        return new SaturatingForwarder(process);
    }

    // Ends the phase and returns its line.
    public string EndPhase()
    {
        _process.StandardInput.WriteLine("next");
        _process.StandardInput.Flush();

        return _process.StandardOutput.ReadLine() ?? throw new InvalidOperationException("The saturating forwarder ended before its report.");
    }

    // In the process of the child; 0 when its input ended.
    public static int Serve(Uri masterUri, int index)
    {
        using var child = (EngineDatabase)LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = masterUri,
            SlowPeerTimeout = SlowPeerTimeout,
        });

        child.OpenAsync().AsTask().GetAwaiter().GetResult();

        var blobs = child.Set("Blob");
        var phase = new Phase();
        var stopping = false;
        var first = 1 + (index * (Callers + 2) * BlobsPerCaller);
        var threads = new List<Thread>();

        for (var caller = 0; caller < Callers; caller++)
        {
            var own = Own(blobs, first + (caller * BlobsPerCaller));

            threads.Add(new Thread(() => Replace(blobs, own, phase, () => Volatile.Read(ref stopping))));
        }

        var looked = Own(blobs, first + (Callers * BlobsPerCaller))[0];
        var cancelled = Own(blobs, first + ((Callers + 1) * BlobsPerCaller));

        threads.Add(new Thread(() => LookUp(child, blobs, looked, phase, () => Volatile.Read(ref stopping))));
        threads.Add(new Thread(() => Cancel(blobs, cancelled, phase, () => Volatile.Read(ref stopping))));

        foreach (var thread in threads)
        {
            thread.IsBackground = true;
            thread.Start();
        }

        Console.WriteLine("ready");
        Console.Out.Flush();

        var applied = child.Counters.PublishedSequence;

        while (Console.In.ReadLine() is not null)
        {
            var now = child.Counters.PublishedSequence;

            Console.WriteLine($"{phase.Take()}; the child applied {now - applied} transactions and is {child.GetLocalStatus().Connection}");
            Console.Out.Flush();
            applied = now;
        }

        Volatile.Write(ref stopping, true);

        foreach (var thread in threads)
        {
            thread.Join();
        }

        return 0;
    }

    public void Dispose()
    {
        _process.StandardInput.Close();
        if (!_process.WaitForExit(SlowPeerTimeout * 2))
        {
            _process.Kill();
        }

        _process.Dispose();
    }

    private static LatticeRecord[] Own(ILatticeSet blobs, int first) =>
        [.. Enumerable.Range(first, BlobsPerCaller).Select(id => blobs.Get((long)id)!)];

    private static void Replace(ILatticeSet blobs, LatticeRecord[] own, Phase phase, Func<bool> stopping)
    {
        for (var next = 0; !stopping(); next++)
        {
            var started = Stopwatch.GetTimestamp();

            try
            {
                blobs.ReplaceAsync(own[next % own.Length]).AsTask().GetAwaiter().GetResult();
                phase.Write(started, failure: null);
            }
            catch (LatticeException failure)
            {
                phase.Write(started, failure.Error.ToString());
                Thread.Sleep(1);
            }
        }
    }

    private static void LookUp(EngineDatabase child, ILatticeSet blobs, LatticeRecord looked, Phase phase, Func<bool> stopping)
    {
        var id = blobs.ReplaceAsync(looked).AsTask().GetAwaiter().GetResult().OperationId;

        while (!stopping())
        {
            var started = Stopwatch.GetTimestamp();

            try
            {
                var state = child.GetOperationStatusAsync(id).AsTask().GetAwaiter().GetResult().State;

                phase.Status(started, state.ToString());

                // A disconnected child answers Unknown at once; the pause keeps that from spinning.
                if (state == LatticeOperationStateEnum.Unknown)
                {
                    Thread.Sleep(1);
                }
            }
            catch (LatticeException failure)
            {
                phase.Status(started, failure.Error.ToString());
                Thread.Sleep(1);
            }
        }
    }

    private static void Cancel(ILatticeSet blobs, LatticeRecord[] own, Phase phase, Func<bool> stopping)
    {
        for (var next = 0; !stopping(); next++)
        {
            using var cancel = new CancellationTokenSource(CancelAfter);
            var started = Stopwatch.GetTimestamp();

            try
            {
                blobs.ReplaceAsync(own[next % own.Length], cancel.Token).AsTask().GetAwaiter().GetResult();
                phase.Cancelled(started, "completed");
            }
            catch (OperationCanceledException)
            {
                phase.Cancelled(started, "withdrawn");
            }
            catch (LatticeException failure)
            {
                phase.Cancelled(started, failure.Error.ToString());
                Thread.Sleep(1);
            }
        }
    }

    // What the callers met in one phase: the outcomes of each kind of call, the longest call, and for writes
    // and lookups the longest gap between two calls that ended, which shows whether they kept progressing.
    private sealed class Phase
    {
        private readonly Lock _lock = new();

        private Kind _writes = new();

        private Kind _lookups = new();

        private Kind _cancels = new();

        public void Write(long started, string? failure) => Record(ref _writes, started, failure ?? "Committed");

        public void Status(long started, string state) => Record(ref _lookups, started, state);

        public void Cancelled(long started, string outcome) => Record(ref _cancels, started, outcome);

        // The line of the phase that ends, and a new phase.
        public string Take()
        {
            lock (_lock)
            {
                var line = $"writes {_writes.Line()}; status lookups {_lookups.Line()}; replaces cancelled after {CancelAfter.TotalMilliseconds} ms {_cancels.Line()}";

                _writes = new Kind();
                _lookups = new Kind();
                _cancels = new Kind();

                return line;
            }
        }

        private void Record(ref Kind kind, long started, string outcome)
        {
            var ended = Stopwatch.GetTimestamp();

            lock (_lock)
            {
                kind.Record(started, ended, outcome);
            }
        }
    }

    private sealed class Kind
    {
        private readonly Dictionary<string, long> _outcomes = [];

        private long _longest;

        private long _longestGap;

        private long _lastEnded = Stopwatch.GetTimestamp();

        public void Record(long started, long ended, string outcome)
        {
            _outcomes[outcome] = _outcomes.GetValueOrDefault(outcome) + 1;
            _longest = Math.Max(_longest, ended - started);
            _longestGap = Math.Max(_longestGap, ended - _lastEnded);
            _lastEnded = ended;
        }

        public string Line()
        {
            var outcomes = _outcomes.Count == 0 ? "none" : string.Join(", ", _outcomes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {pair.Value}"));
            var gap = Math.Max(_longestGap, Stopwatch.GetTimestamp() - _lastEnded);

            return $"({outcomes}), longest {Milliseconds(_longest)} ms, longest gap between two ends {Milliseconds(gap)} ms";
        }

        private static string Milliseconds(long ticks) => (ticks * 1_000.0 / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);
    }
}
