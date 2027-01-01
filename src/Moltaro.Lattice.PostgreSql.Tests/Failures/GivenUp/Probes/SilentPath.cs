using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp.Probes;

// The path of a master to its store, which goes silent for a while and loses nothing meanwhile, or loses a connection for good.
// It is a proxy in front of a server in a container, or of the one that LATTICE_SILENT_STORE names. A run by hand gives a real
// path with LATTICE_SILENT_CUT, _MEND and _LOSE, commands of the shell: _STORE leads over it then, and _BESIDE past it.
// It notes when each command ran, what each call of the master came to (Watch) and when a real path was back (PulseAsync).
internal sealed class SilentPath : IAsyncDisposable
{
    // A pulse is given up before the system repeats its request after a second, so each shows the path at one moment.
    private static readonly TimeSpan PulseInterval = TimeSpan.FromSeconds(0.1);
    private static readonly TimeSpan PulsePatience = TimeSpan.FromSeconds(0.9);

    private readonly NetworkProxy? _proxy;

    // The clock of every time here, and the time of day at its start.
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DateTime _start = DateTime.UtcNow;

    private readonly List<Command> _commands = [];

    // Protects the lists below, which the engine and the pulses fill on any thread.
    private readonly Lock _gate = new();
    private readonly List<Pulse> _pulses = [];
    private readonly List<(TimeSpan At, string What)> _notes = [];

    // Of the master watched last. One that did not close goes on noting in a list of its own.
    private List<StoreCall> _calls = [];

    private Task _pulsing = Task.CompletedTask;
    private volatile bool _isDisposed;

    private SilentPath(NetworkProxy? proxy, string connectionString, string beside)
    {
        _proxy = proxy;
        ConnectionString = connectionString;
        Beside = beside;
    }

    public string ConnectionString { get; }

    // Reaches the same server while the path is silent.
    public string Beside { get; }

    public TimeSpan Now => _clock.Elapsed;

    // The store of the master watched last.
    public string Store { get; private set; } = "";

    // A command that failed leaves the path as it was before.
    public bool IsCut => _commands is [.., { Name: "CUT" }];

    public static async Task<SilentPath> OfAsync(EncryptedServer encrypted, bool tls)
    {
        var store = Given("STORE") ?? (await encrypted.StartedAsync()).ConnectionString;
        if (Given("CUT") is not null)
        {
            return new(null, Over(store, tls), Given("BESIDE") ?? store);
        }

        // The systems of both sides take little ahead of the proxy, so that a large write is stuck while it is still being sent.
        var proxy = new NetworkProxy(store, buffer: 64 * 1024);
        return new(proxy, Over(proxy.ConnectionString, tls), store);
    }

    public async Task CutAsync()
    {
        var started = Now;
        _proxy?.StopReceiving();
        _proxy?.HoldReplies();
        await RunAsync("CUT", started);

        // The proxy takes every connection itself, so there a pulse would show nothing.
        if (_proxy is null)
        {
            _pulsing = PulseAsync();
        }
    }

    // Returns once the path is back, so that what a probe waits from now on is a time in which it was.
    public async Task MendAsync()
    {
        var started = Now;
        _proxy?.ReleaseReplies();
        _proxy?.Restore();
        await RunAsync("MEND", started);
        await _pulsing.WaitAsync(TestWait.Bound);
    }

    // The provider for the master whose calls are noted. The removal of receipts is not: the first is due after 15 minutes.
    public ILatticePersistenceProvider Watch(ILatticePersistenceProvider provider, string store)
    {
        Store = store;
        lock (_gate)
        {
            _calls = [];
            return new WatchedStore(provider, this, _calls);
        }
    }

    public void Note(string what)
    {
        lock (_gate)
        {
            _notes.Add((Now, what));
        }
    }

    // When it was noted first since the moment, null when it was not.
    public TimeSpan? NotedSince(TimeSpan begin, string what)
    {
        lock (_gate)
        {
            return _notes.Where(note => note.At >= begin && note.What == what).Min(note => (TimeSpan?)note.At);
        }
    }

    // The last answer the master got before the moment, and the first question after it, which had none until then.
    public (TimeSpan Answer, TimeSpan Question) LastHeard(TimeSpan before)
    {
        lock (_gate)
        {
            var answer = _calls.Where(call => call.Failure is null && call.Ended < before).Select(call => call.Ended!.Value).DefaultIfEmpty().Max();
            return (answer, _calls.Where(call => call.Began >= answer && call.Began < before).Select(call => call.Began).DefaultIfEmpty(answer).Min());
        }
    }

    // The silences that began since the moment and have ended.
    public IReadOnlyList<Silence> SilencesSince(TimeSpan begin)
    {
        var silences = new List<Silence>();
        for (var index = 1; index < _commands.Count; index++)
        {
            var (cut, mend) = (_commands[index - 1], _commands[index]);
            if (mend.Name == "MEND" && cut.Started >= begin)
            {
                var (answer, question) = LastHeard(mend.Started);
                var next = _commands.ElementAtOrDefault(index + 1);
                silences.Add(new(answer, question, cut, mend, BackAfter(cut, mend, next), next, AnswerBetween(mend.Started, next?.Returned ?? TimeSpan.MaxValue)));
            }
        }

        return silences;
    }

    // All that happened since the moment, a line for each, with the time of day to lay it beside the log of the server.
    public IReadOnlyList<string> HistorySince(TimeSpan begin)
    {
        lock (_gate)
        {
            return
            [
                .. _commands.Select(command => (At: command.Started, What: $"{command.Name}: returned after {(command.Returned - command.Started).TotalSeconds:F2} s"))
                    .Concat(_calls.Select(call => (At: call.Began, What: call.Describe())))
                    .Concat(_notes)
                    .Where(line => line.At >= begin)
                    .OrderBy(line => line.At)
                    .Select(line => $"{TimeOfDay(line.At)} (+{(line.At - begin).TotalSeconds:F1} s) {line.What}"),
            ];
        }
    }

    // The questions of the master that were out at some moment while the path was back after this silence.
    public string QuestionsAfter(Silence silence)
    {
        lock (_gate)
        {
            var questions = _calls.Where(call => call.Began < silence.Next!.Returned && !(call.Ended < silence.Back.Earliest))
                .Select(call => $"at {(call.Began - silence.Back.Latest).TotalSeconds:+0.0;-0.0} s {call.Describe()}")
                .DefaultIfEmpty("none");
            return string.Join(", ", questions);
        }
    }

    public string Between(TimeSpan from, TimeSpan to) => $"from {TimeOfDay(from)} to {TimeOfDay(to)}";

    // The connections open now go silent for good once the server has been given so many bytes from now on. How much of a write
    // passes on a real path is not known, and LoseAsync alone cuts it.
    public Task SilentAtByteAsync(int bytes)
    {
        if (_proxy is null)
        {
            return Task.CompletedTask;
        }

        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _proxy.AtByte(bytes, () =>
        {
            _proxy.SilenceOpen();
            silent.SetResult();
        });
        return silent.Task;
    }

    // The connections open now are silent for good, and new ones pass.
    public async Task LoseAsync()
    {
        Assert.SkipWhen(_proxy is null && Given("LOSE") is null, "LATTICE_SILENT_LOSE does not say how the real path loses a connection.");
        var started = Now;
        _proxy?.SilenceOpen();
        await RunAsync("LOSE", started);
    }

    // The system of the client gives the lost connections up, at the latest once a test has seen what it wants.
    public void EndLost() => _proxy?.CutSilent();

    // The process of the server that holds the store.
    public Task<(int Pid, DateTime Started)> LeaderAsync(string store) => PostgreSqlDatabase.LeadershipBackendAsync(Beside, store);

    // Returns once the server has ended the process of a silent client, which frees the store. On a real path the server does it
    // by itself, after some 10 seconds, on Windows after some 25; the proxy still answers for the client, so there it is told.
    // The master may have ended that process already, and Windows gives its ID again within seconds: also to the connection here.
    public async Task NoticeAsync((int Pid, DateTime Started) process)
    {
        await using var connection = new NpgsqlConnection(Beside);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        if (_proxy is null)
        {
            await using var ended = new NpgsqlCommand("SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE pid = $1 AND backend_start = $2)", connection);
            ended.Parameters.AddWithValue(process.Pid);
            ended.Parameters.AddWithValue(process.Started);
            await Eventually.HoldsAsync(async token => (bool)(await ended.ExecuteScalarAsync(token))!, "The server keeps the process of a silent client.");
            return;
        }

        await using var end = new NpgsqlCommand("SELECT pg_terminate_backend(pid, 10000) FROM pg_stat_activity WHERE pid = $1 AND backend_start = $2", connection);
        end.Parameters.AddWithValue(process.Pid);
        end.Parameters.AddWithValue(process.Started);
        await end.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposed = true;
        await _pulsing;
        if (_proxy is not null)
        {
            await _proxy.DisposeAsync();
        }
    }

    // With the connect timeout of the driver by default, not the minute that the lane gives.
    private static string Over(string connectionString, bool tls) => new NpgsqlConnectionStringBuilder(connectionString)
    {
        SslMode = tls ? SslMode.Require : SslMode.Disable,
        Timeout = new NpgsqlConnectionStringBuilder().Timeout,
    }.ConnectionString;

    private static string? Given(string name) => Environment.GetEnvironmentVariable($"LATTICE_SILENT_{name}");

    private string TimeOfDay(TimeSpan at) => (_start + at).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    // While the path is silent, a connection of its own to the server every so often, until one is answered. It says nothing and
    // ends at once, so that the server sees one or two that come to nothing. None goes out while a command cuts the path: on
    // Windows it could undo a part of it.
    private async Task PulseAsync()
    {
        var server = new NpgsqlConnectionStringBuilder(ConnectionString);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (!answered.Task.IsCompleted && !_isDisposed)
        {
            _ = SendAsync(server.Host!, server.Port, answered);
            await Task.WhenAny(answered.Task, Task.Delay(PulseInterval));
        }
    }

    private async Task SendAsync(string host, int port, TaskCompletionSource answered)
    {
        var pulse = new Pulse(Now);
        lock (_gate)
        {
            _pulses.Add(pulse);
        }

        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        using var patience = new CancellationTokenSource(PulsePatience);
        try
        {
            await socket.ConnectAsync(host, port, patience.Token);
        }
        catch (Exception silent) when (silent is OperationCanceledException or SocketException)
        {
            return;
        }

        lock (_gate)
        {
            pulse.Answered = Now;
            var missed = _pulses.LastOrDefault(earlier => earlier.Answered is null && earlier.Sent < pulse.Sent);
            _notes.Add((pulse.Sent, $"pulse: answered at {TimeOfDay(Now)} on port {((IPEndPoint)socket.LocalEndPoint!).Port}, "
                + $"the last one before without an answer went out at {(missed is null ? "no time" : TimeOfDay(missed.Sent))}"));
        }

        answered.TrySetResult();
    }

    // When the path was back: after the last pulse that got no answer and before the first answer to one, or somewhere between
    // the start and the return of the command where no pulse says it. An answer before the command shows a path that was not silent.
    private Moment BackAfter(Command cut, Command mend, Command? next)
    {
        lock (_gate)
        {
            var pulses = _pulses.Where(pulse => pulse.Sent >= cut.Returned && (next is null || pulse.Sent < next.Started)).ToList();
            if (pulses.Where(pulse => pulse.Answered is not null).MinBy(pulse => pulse.Answered) is not { Answered: { } back } first)
            {
                return new(mend.Started, mend.Returned);
            }

            var missed = pulses.Where(pulse => pulse.Answered is null && pulse.Sent < first.Sent).Select(pulse => pulse.Sent).DefaultIfEmpty(cut.Returned).Max();
            return new(missed < mend.Started && mend.Started < back ? mend.Started : missed, back);
        }
    }

    private TimeSpan? AnswerBetween(TimeSpan from, TimeSpan to)
    {
        lock (_gate)
        {
            return _calls.Where(call => call.Failure is null && call.Ended >= from && call.Ended <= to).Min(call => call.Ended);
        }
    }

    private async Task RunAsync(string name, TimeSpan started)
    {
        if (Given(name) is { } command)
        {
            var start = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe", $"/d /c {command}")
                : new ProcessStartInfo("/bin/bash", ["-c", command]);
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using var shell = Process.Start(start)!;
            var output = OwnThread.Run(shell.StandardOutput.ReadToEnd);
            var errors = OwnThread.Run(shell.StandardError.ReadToEnd);
            await shell.WaitForExitAsync().WaitAsync(TestWait.Bound);
            if (shell.ExitCode != 0)
            {
                Assert.Fail($"Exit {shell.ExitCode}: {command}\n{await output}{await errors}");
            }
        }

        _commands.Add(new(name, started, Now));
    }

    private async ValueTask<T> NoteAsync<T>(List<StoreCall> calls, string name, Func<ValueTask<T>> make, CancellationToken token)
    {
        var call = new StoreCall(name, Now);
        lock (_gate)
        {
            calls.Add(call);
        }

        try
        {
            var result = await make();

            // The engine does not hear a call that it has given up.
            End(token.IsCancellationRequested ? "answered too late" : null);
            return result;
        }
        catch (Exception failure)
        {
            End(failure is LatticeException { Error: var error } ? $"{error}" : failure.GetType().Name);
            throw;
        }

        void End(string? failure)
        {
            lock (_gate)
            {
                call.Ended = Now;
                call.Failure = failure;
            }
        }
    }

    // It took effect at some moment between its start and its return.
    public sealed record Command(string Name, TimeSpan Started, TimeSpan Returned);

    public sealed record Moment(TimeSpan Earliest, TimeSpan Latest);

    // A silence as the master met it: the last answer before it, the first question after that one, the moment when the path was
    // back, and the next answer, null when the path was silent again first.
    public sealed record Silence(TimeSpan Answer, TimeSpan Question, Command Cut, Command Mend, Moment Back, Command? Next, TimeSpan? Confirmed);

    private sealed class Pulse(TimeSpan sent)
    {
        public TimeSpan Sent => sent;

        public TimeSpan? Answered { get; set; }
    }

    private sealed class StoreCall(string name, TimeSpan began)
    {
        public TimeSpan Began => began;

        // Null while the provider has not returned.
        public TimeSpan? Ended { get; set; }

        // Null for an answer.
        public string? Failure { get; set; }

        public string Describe() => Ended is { } ended ? $"{name}: {Failure ?? "answered"} after {(ended - began).TotalSeconds:F2} s" : $"{name}: still out";
    }

    private sealed class WatchedStore(ILatticePersistenceProvider store, SilentPath path, List<StoreCall> calls) : ILatticePersistenceProvider
    {
        public async ValueTask<ILatticePersistenceSession> OpenAsync(
            ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
            new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), path, calls);

        private sealed class Session(ILatticePersistenceSession inner, SilentPath path, List<StoreCall> calls) : PassingSession(inner)
        {
            public override ValueTask<ulong> CommitAsync(
                ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
                ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken) =>
                path.NoteAsync(calls, "commit",
                    () => base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, cancellationToken), cancellationToken);

            public override ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
                ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken) =>
                path.NoteAsync(calls, "lookup", () => base.FindReceiptsAsync(operationIds, cancellationToken), cancellationToken);

            public override ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) =>
                path.NoteAsync(calls, "confirmation", () => base.ConfirmLeadershipAsync(cancellationToken), cancellationToken);
        }
    }
}
