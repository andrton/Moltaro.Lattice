using System.Diagnostics;
using System.Globalization;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.GivenUp.Probes;

// The path of a master to its store, which goes silent for a while and loses nothing meanwhile, or loses a connection for good.
// It is a proxy in front of a server in a container, or of the one that LATTICE_SILENT_STORE names. A run by hand gives a real
// path with LATTICE_SILENT_CUT, _MEND and _LOSE, commands of the shell: _STORE leads over it then, and _BESIDE past it.
// It notes when each command ran and what each call of the master came to (Watch): a command can be late on a busy machine.
internal sealed class SilentPath : IAsyncDisposable
{
    private readonly NetworkProxy? _proxy;

    // The clock of every time here, and the time of day at its start.
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DateTime _start = DateTime.UtcNow;

    private readonly List<Command> _commands = [];

    // Under itself, since the engine calls its store on any thread.
    private readonly List<StoreCall> _calls = [];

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
    }

    public async Task MendAsync()
    {
        var started = Now;
        _proxy?.ReleaseReplies();
        _proxy?.Restore();
        await RunAsync("MEND", started);
    }

    // The provider for the master whose calls are noted. The removal of receipts is not: the first is due after 15 minutes.
    public ILatticePersistenceProvider Watch(ILatticePersistenceProvider store) => new WatchedStore(store, this);

    // The last answer the master got before the moment, and the first question after it, which had none until then.
    public (TimeSpan Answer, TimeSpan Question) LastHeard(TimeSpan before)
    {
        lock (_calls)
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
                silences.Add(new(answer, question, cut, mend, next, AnswerBetween(mend.Started, next?.Returned ?? TimeSpan.MaxValue)));
            }
        }

        return silences;
    }

    // All that happened since the moment, a line for each, with the time of day to lay it beside the log of the server.
    public IReadOnlyList<string> HistorySince(TimeSpan begin)
    {
        lock (_calls)
        {
            var calls = _calls.Select(call => (At: call.Began, What: call.Ended is { } ended
                ? $"{call.Name}: {call.Failure ?? "answered"} after {(ended - call.Began).TotalSeconds:F2} s"
                : $"{call.Name}: still out"));
            return
            [
                .. _commands.Select(command => (At: command.Started, What: $"{command.Name}: returned after {(command.Returned - command.Started).TotalSeconds:F2} s"))
                    .Concat(calls)
                    .Where(line => line.At >= begin)
                    .OrderBy(line => line.At)
                    .Select(line => $"{TimeOfDay(line.At, "HH:mm:ss.fff")} (+{(line.At - begin).TotalSeconds:F1} s) {line.What}"),
            ];
        }
    }

    public string Between(TimeSpan from, TimeSpan to) => $"from {TimeOfDay(from, "HH:mm:ss")} to {TimeOfDay(to, "HH:mm:ss")}";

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
    public async Task<int> LeaderAsync(string store)
    {
        await using var connection = new NpgsqlConnection(Beside);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var leader = new NpgsqlCommand(PostgreSqlDatabase.StoreLockBackend, connection);
        leader.Parameters.AddWithValue(store);
        return (int)(await leader.ExecuteScalarAsync())!;
    }

    // Returns once the server has ended the process of a silent client, which frees the store. On a real path the server does it
    // by itself, after some 10 seconds, on Windows after some 25; the proxy still answers for the client, so there it is told.
    public async Task NoticeAsync(int process)
    {
        await using var connection = new NpgsqlConnection(Beside);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        if (_proxy is null)
        {
            await using var ended = new NpgsqlCommand("SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE pid = $1)", connection);
            ended.Parameters.AddWithValue(process);
            await Eventually.HoldsAsync(async token => (bool)(await ended.ExecuteScalarAsync(token))!, "The server keeps the process of a silent client.");
            return;
        }

        await using var end = new NpgsqlCommand("SELECT pg_terminate_backend($1, 10000)", connection);
        end.Parameters.AddWithValue(process);
        await end.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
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

    private string TimeOfDay(TimeSpan at, string format) => (_start + at).ToString(format, CultureInfo.InvariantCulture);

    private TimeSpan? AnswerBetween(TimeSpan from, TimeSpan to)
    {
        lock (_calls)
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

    private async ValueTask<T> NoteAsync<T>(string name, Func<ValueTask<T>> make, CancellationToken token)
    {
        var call = new StoreCall(name, Now);
        lock (_calls)
        {
            _calls.Add(call);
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
            lock (_calls)
            {
                call.Ended = Now;
                call.Failure = failure;
            }
        }
    }

    // It took effect at some moment between its start and its return.
    public sealed record Command(string Name, TimeSpan Started, TimeSpan Returned);

    // A silence as the master met it: the last answer before it, the first question after that one, and the next answer, null
    // when the path was silent again first. It is told at its longest, until the path was back for certain.
    public sealed record Silence(TimeSpan Answer, TimeSpan Question, Command Cut, Command Mend, Command? Next, TimeSpan? Confirmed)
    {
        public TimeSpan SinceAnswer => Mend.Returned - Answer;

        public TimeSpan SinceQuestion => Mend.Returned - Question;
    }

    private sealed class StoreCall(string name, TimeSpan began)
    {
        public string Name => name;

        public TimeSpan Began => began;

        // Null while the provider has not returned.
        public TimeSpan? Ended { get; set; }

        // Null for an answer.
        public string? Failure { get; set; }
    }

    private sealed class WatchedStore(ILatticePersistenceProvider store, SilentPath path) : ILatticePersistenceProvider
    {
        public async ValueTask<ILatticePersistenceSession> OpenAsync(
            ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
            new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), path);

        private sealed class Session(ILatticePersistenceSession inner, SilentPath path) : PassingSession(inner)
        {
            public override ValueTask<ulong> CommitAsync(
                ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
                ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken) =>
                path.NoteAsync("commit", () => base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, reportProgress, cancellationToken),
                    cancellationToken);

            public override ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
                ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken) =>
                path.NoteAsync("lookup", () => base.FindReceiptsAsync(operationIds, cancellationToken), cancellationToken);

            public override ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) =>
                path.NoteAsync("confirmation", () => base.ConfirmLeadershipAsync(cancellationToken), cancellationToken);
        }
    }
}
