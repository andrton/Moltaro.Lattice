using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// A provider that holds each call to its word (ILatticePersistenceSession): the call ends in the time given (end) after its
// last progress, a group told as refused is not in the store at once and is not sent again, and a save or a move of the
// base told as refused changed nothing, for which it looks into the schema on a connection of its own. It can fire the
// tokens of the calls in progress, as the engine does at a timeout. The network tells how many bytes it has taken (sent).
internal sealed class WitnessProvider(
    ILatticePersistenceProvider store, Func<long> sent, TimeSpan attempt, TimeSpan end, string direct, string schema) : ILatticePersistenceProvider
{
    private const string Removed = "nothing";

    private readonly ConcurrentDictionary<Call, bool> _running = new();
    private readonly ConcurrentDictionary<LatticeOperationId, bool> _refused = new();
    private readonly ConcurrentQueue<Task> _firing = new();

    // The call in whose flow the driver reads, also once the call has returned at its token and left the driver behind.
    private readonly AsyncLocal<Call?> _reading = new();

    private int _looked;
    private int _unansweredLookups;
    private int _outlasted;
    private int _unsent;
    private int _baseChanges;
    private int _movesRefused;
    private int _movesRefusedAtToken;

    // What saves and moves of the base that ended without a word may still change: the store may commit one of them until
    // the next change of the base has succeeded. Used by one call of the base at a time: whoever asks for the next one waits
    // first for a save that the engine gave up (RunningEndedAsync).
    private readonly HashSet<(string Key, string Hash)> _open = [];

    // What a call did against its word, in the order they ended.
    public ConcurrentQueue<string> Violations { get; } = new();

    // How many calls were told as refused or cancelled, and so looked for in the store.
    public int Looked => _looked;

    // Every call that ended, with what it reported.
    public ConcurrentQueue<string> Ended { get; } = new();

    public string Running => string.Join(", ", _running.Keys.Select(call => $"{call.Name} for {Stopwatch.GetElapsedTime(call.Began).TotalSeconds:F1} s"));

    // How many lookups have failed.
    public int UnansweredLookups => Volatile.Read(ref _unansweredLookups);

    // How many calls had their token fired or were silent for so long that they may have failed for it, as on a computer
    // that stands still for a moment. A connect fails by a time of its own, about as long as an attempt.
    public int Outlasted => Volatile.Read(ref _outlasted);

    // How many commits were cancelled before anything of them was sent.
    public int Unsent => Volatile.Read(ref _unsent);

    // What a call of the name given may be told once the driver has read its refusal, and whether its token has fired; null for
    // one that cannot be refused.
    public Func<string, bool, LatticeErrorEnum[]?>? Refusal { get; set; }

    // How many saves and moves of the base have succeeded.
    public int BaseChanges => Volatile.Read(ref _baseChanges);

    // How many moves of the base ended with their refusal read, before their token had fired and after it. The second ones may be
    // told either way, so a search that meets no first one shows nothing of a refused move.
    public int MovesRefused => Volatile.Read(ref _movesRefused);

    public int MovesRefusedAtToken => Volatile.Read(ref _movesRefusedAtToken);

    private long Sent => sent();

    // For whoever sees the driver throw a refusal inside itself, on that thread: the driver has read it for the call in whose
    // flow it runs. One that has returned already is judged no more. A refusal outside every call would be held to none.
    public void RefusalRead()
    {
        if (_reading.Value is { } call)
        {
            call.IsRefused = true;
        }
        else
        {
            Violations.Enqueue("The driver read a refusal outside the flow of every call.");
        }
    }

    // Once every call that runs now has ended.
    public Task RunningEndedAsync() => Task.WhenAll(_running.Keys.Select(call => call.Ended.Task));

    // The operations told as refused and not sent again by the application: none may be in the store.
    public async Task LookAgainAsync()
    {
        if (!_refused.IsEmpty && await IsStoredAsync([.. _refused.Keys]))
        {
            Violations.Enqueue("An operation whose group was told as refused is in the store.");
        }
    }

    // Each on a thread of its own: the driver sends its cancel request inside this call and waits there for the server to end
    // that connection, for about the connect Timeout when no answer comes.
    public void FireTokens()
    {
        foreach (var call in _running.Keys)
        {
            _firing.Enqueue(OwnThread.Run(call.Fire));
        }
    }

    // Once everybody who listens to a token fired so far was told; fails with what one of them threw.
    public Task TokensFiredAsync() => Task.WhenAll(_firing).WaitAsync(TestWait.Bound);

    // The application sends the operation again.
    public void Repeats(LatticeOperationId id) => _refused.TryRemove(id, out _);

    public async ValueTask<ILatticePersistenceSession> OpenAsync(
        ReadOnlyMemory<byte>? initialCatalog, Action<ReadOnlyMemory<byte>> checkCatalog, uint leadershipNonce, CancellationToken cancellationToken) =>
        new Session(await store.OpenAsync(initialCatalog, checkCatalog, leadershipNonce, cancellationToken), this);

    private async Task<bool> IsStoredAsync(LatticeOperationId[] ids)
    {
        await using var connection = new NpgsqlConnection(direct);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var find = new NpgsqlCommand($"SELECT EXISTS (SELECT FROM {schema}.receipts WHERE operation_id = ANY($1))", connection);
        find.Parameters.AddWithValue(ids.Select(id => id.ToString()).ToArray());
        return await find.ExecuteScalarAsync() is true;
    }

    // The base in the store: its position, and the hash of the image of each root.
    private async Task<Dictionary<string, string>> ReadBaseAsync()
    {
        await using var connection = new NpgsqlConnection(direct);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var read = new NpgsqlCommand($"""
            SELECT 'position', concat(sequence, ' ', md5(state)) FROM {schema}.base_position
            UNION ALL SELECT root_id::text, md5(data) FROM {schema}.base
            """, connection);
        await using var rows = await read.ExecuteReaderAsync();
        var held = new Dictionary<string, string>();
        while (await rows.ReadAsync())
        {
            held.Add(rows.GetString(0), rows.GetString(1));
        }

        return held;
    }

    private static string Hash(ReadOnlySequence<byte> data) => Convert.ToHexStringLower(MD5.HashData(data.ToArray()));

    private static bool SaysNothingChanged(Exception? error) =>
        error is OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable };

    private async Task<T> WatchAsync<T>(string name, Action? reportProgress, CancellationToken token, Func<Action, CancellationToken, ValueTask<T>> send,
        Func<Exception?, Task>? afterwards = null)
    {
        using var call = new Call(name, reportProgress, token);
        _running.TryAdd(call, true);
        _reading.Value = call;
        Exception? failure = null;
        try
        {
            return await send(call.Report, call.Token);
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            // Whether the token fired during the call. One that fires from here on sends no cancel request for it.
            var fired = call.Token.IsCancellationRequested;
            var silent = Stopwatch.GetElapsedTime(call.LastProgress);
            var told = failure is LatticeException { Error: var error } ? error.ToString() : failure?.GetType().Name ?? "ok";
            Ended.Enqueue($"{name} {told} {Stopwatch.GetElapsedTime(call.Began).TotalMilliseconds:F0} ms");
            if (call.IsRefused && name.StartsWith("move", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref fired ? ref _movesRefusedAtToken : ref _movesRefused);
            }

            if (call.IsRefused && Refusal?.Invoke(name, fired) is { } allowed && !(failure is LatticeException refused && allowed.Contains(refused.Error)))
            {
                Violations.Enqueue($"The driver read the refusal of the {name}, which was told as {told}.");
            }

            if (failure is not null && name == "lookup")
            {
                Interlocked.Increment(ref _unansweredLookups);
            }

            if (fired || silent > attempt / 2)
            {
                Interlocked.Increment(ref _outlasted);
            }

            if (silent > end)
            {
                Violations.Enqueue($"{name} ended {silent.TotalSeconds:F1} s after its last progress, with {told}.");
            }

            if (afterwards is not null)
            {
                await LookAsync(name, () => afterwards(failure));
            }

            _running.TryRemove(call, out _);
            call.Ended.SetResult();
        }
    }

    // A look that fails is a violation of its own: the engine gets what the store said of the call.
    private async Task LookAsync(string name, Func<Task> look)
    {
        try
        {
            await look();
        }
        catch (Exception error)
        {
            Violations.Enqueue($"The look into the store for the {name} failed: {error}");
        }
    }

    private sealed class Session(ILatticePersistenceSession inner, WitnessProvider provider) : PassingSession(inner)
    {
        public override async ValueTask<ulong> CommitAsync(
            ulong expectedSequence, long lastRootId, ReadOnlyMemory<byte> admissionState,
            ReadOnlyMemory<LatticePersistenceDecision> decisions, Action reportProgress, CancellationToken cancellationToken)
        {
            var ids = decisions.ToArray().Select(decision => decision.Admission.OperationId).ToArray();
            foreach (var id in ids.Where(provider._refused.ContainsKey))
            {
                provider.Violations.Enqueue($"The operation {id} was sent again after its group was told as refused.");
            }

            var before = provider.Sent;
            var bytes = decisions.ToArray().Sum(decision => decision.Effects?.Length ?? 0);
            return await provider.WatchAsync($"commit of {ids.Length} writes, {bytes} bytes", reportProgress, cancellationToken,
                (report, token) => base.CommitAsync(expectedSequence, lastRootId, admissionState, decisions, report, token), async failure =>
                {
                    if (failure is OperationCanceledException && provider.Sent == before)
                    {
                        Interlocked.Increment(ref provider._unsent);
                    }

                    if (!SaysNothingChanged(failure) || ids.Length == 0)
                    {
                        return;
                    }

                    foreach (var id in ids)
                    {
                        provider._refused.TryAdd(id, true);
                    }

                    Interlocked.Increment(ref provider._looked);
                    if (await provider.IsStoredAsync(ids))
                    {
                        provider.Violations.Enqueue($"A group of {ids.Length} writes, {bytes} bytes, is in the store and was told as {failure}");
                    }
                });
        }

        public override async ValueTask<IReadOnlyList<LatticePersistenceReceipt?>> FindReceiptsAsync(
            ReadOnlyMemory<LatticeOperationId> operationIds, CancellationToken cancellationToken) =>
            await provider.WatchAsync("lookup", null, cancellationToken, (_, token) => base.FindReceiptsAsync(operationIds, token));

        public override async ValueTask<bool> ConfirmLeadershipAsync(CancellationToken cancellationToken) =>
            await provider.WatchAsync("confirmation", null, cancellationToken, (_, token) => base.ConfirmLeadershipAsync(token));

        public override ValueTask SaveBaseAsync(
            ReadOnlyMemory<long> removedRootIds, ReadOnlyMemory<LatticeSavedRoot> roots, Action reportProgress,
            CancellationToken cancellationToken) =>
            ChangeBaseAsync($"save of {roots.Length} roots, {roots.ToArray().Sum(root => root.Image.Length)} bytes", reportProgress, cancellationToken,
                (report, token) => base.SaveBaseAsync(removedRootIds, roots, report, token),
                roots.ToArray().Select(root => (root.RootId.ToString(CultureInfo.InvariantCulture), Hash(root.Image)))
                    .Concat(removedRootIds.ToArray().Select(id => (id.ToString(CultureInfo.InvariantCulture), Removed))));

        public override ValueTask MoveBaseAsync(ulong sequence, ReadOnlyMemory<byte> state, CancellationToken cancellationToken) =>
            ChangeBaseAsync($"move to {sequence}", null, cancellationToken, (_, token) => base.MoveBaseAsync(sequence, state, token),
                [("position", $"{sequence} {Hash(new ReadOnlySequence<byte>(state))}")]);

        private async ValueTask ChangeBaseAsync(string name, Action? reportProgress, CancellationToken token,
            Func<Action, CancellationToken, ValueTask> change, IEnumerable<(string, string)> changes)
        {
            Dictionary<string, string>? before = null;
            await provider.LookAsync(name, async () => before = await provider.ReadBaseAsync());
            await provider.WatchAsync(name, reportProgress, token, async (report, attempt) =>
            {
                await change(report, attempt);
                return true;
            }, async failure =>
            {
                if (failure is null)
                {
                    Interlocked.Increment(ref provider._baseChanges);
                    provider._open.Clear();
                    return;
                }

                if (!SaysNothingChanged(failure))
                {
                    provider._open.UnionWith(changes);
                    return;
                }

                if (before is null)
                {
                    return;
                }

                Interlocked.Increment(ref provider._looked);
                var after = await provider.ReadBaseAsync();
                var changed = before.Keys.Union(after.Keys).Select(key => (key, after.GetValueOrDefault(key, Removed)))
                    .Where(change => change.Item2 != before.GetValueOrDefault(change.key, Removed) && !provider._open.Contains(change)).ToArray();
                if (changed.Length > 0)
                {
                    provider.Violations.Enqueue($"The {name} changed {string.Join(", ", changed)} of the base and was told as {failure}");
                }
            });
        }
    }

    private sealed class Call(string name, Action? reportProgress, CancellationToken token) : IDisposable
    {
        private readonly CancellationTokenSource _source = CancellationTokenSource.CreateLinkedTokenSource(token);
        private long _lastProgress = Stopwatch.GetTimestamp();
        private volatile bool _isRefused;

        public string Name { get; } = name;

        public long Began { get; } = Stopwatch.GetTimestamp();

        public long LastProgress => Volatile.Read(ref _lastProgress);

        public CancellationToken Token => _source.Token;

        // Whether the driver has read that the store refuses it.
        public bool IsRefused
        {
            get => _isRefused;
            set => _isRefused = value;
        }

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report()
        {
            Volatile.Write(ref _lastProgress, Stopwatch.GetTimestamp());
            reportProgress?.Invoke();
        }

        public void Fire()
        {
            try
            {
                _source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The call has ended.
            }
        }

        public void Dispose() => _source.Dispose();
    }
}
