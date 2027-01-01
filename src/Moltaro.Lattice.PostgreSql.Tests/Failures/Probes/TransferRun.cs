using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Replication;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Failures.Probes;

// One master on a store of its own, whose writes and checkpoints of random sizes around that of a large call meet a
// refusal of the store and a fault of the network, each at a random point. The model holds what every caller was told.
// The seed decides everything but the order in which the threads and the server meet the fault.
internal sealed class TransferRun(string direct, int seed, bool logging)
{
    private const int Slots = 4;
    private const int ConnectSeconds = 2;

    // What the end of a call may take beyond its bound on a computer that stands still for a moment. A call that ends only
    // with the fault ends later still: the fault then lasts for TestWait.Bound.
    private static readonly TimeSpan Lag = TimeSpan.FromSeconds(20);

    private readonly Random _random = new(seed);
    private readonly string _store = $"transfer_{seed}";
    private readonly RandomRefusal _refusal = new(direct, $"transfer_{seed}");
    private readonly List<Write> _writes = [];
    private readonly Dictionary<long, (int Seed, int Bytes)> _model = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private WitnessProvider _provider = null!;
    private EngineDatabase _master = null!;
    private int _values;

    // Whether a fault was met since the last checkpoint that changed the base, and how many calls had outlasted their attempt
    // then. One that had nothing to save succeeds without a call, and so says nothing of the connection.
    private bool _faulted;
    private int _outlasted;

    private enum ToldEnum
    {
        Nothing,
        Committed,
        Rejected,
        Refused,
    }

    private enum ChangeEnum
    {
        Upsert,
        Insert,
        Delete,
    }

    public List<string> Steps { get; } = [];

    // How many writes were told each outcome, and how many steps met their fault or a refusal.
    public Dictionary<string, int> Seen { get; } = [];

    // Either may have ended the connection of the base: the next call then fails when it meets that
    // (ILatticePersistenceSession).
    private bool BaseMayHaveEnded => _faulted || _provider.Outlasted > _outlasted;

    public string Calls => _provider is null ? "" : $"{string.Join("; ", _provider.Ended.TakeLast(40))}. Running: {_provider.Running}";

    public async Task PlayAsync()
    {
        await using var proxy = new NetworkProxy(direct);
        AppDomain.CurrentDomain.FirstChanceException += OnThrown;
        try
        {
            for (var life = _random.Next(1, 3); life > 0; life--)
            {
                await LiveAsync(proxy);
                await VerifyAsync();
            }
        }
        catch (Exception failure)
        {
            // An error that the proxy tells at its end replaces this one, and the report prints the steps.
            Note($"failed with {failure}");
            throw;
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnThrown;
        }
    }

    private void OnThrown(object? sender, FirstChanceExceptionEventArgs thrown)
    {
        if (thrown.Exception is PostgresException error && error.MessageText == $"refused by {_store}")
        {
            _provider.RefusalRead();
        }
    }

    public Task DropAsync() => RunAsync($"DROP SCHEMA IF EXISTS {_store} CASCADE; DROP SCHEMA IF EXISTS {_store}_refusal CASCADE");

    private async Task LiveAsync(NetworkProxy proxy)
    {
        var plain = _random.Next(2) == 0;
        var drawn = TimeSpan.FromSeconds(_random.Next(1, 3));

        // On a path that needs longer for the most a call sends without a report of progress, no attempt would ever succeed.
        // The margin is for what shares the path with it. The provider still judges the silence of a call by the time drawn,
        // which is also about that of a connect.
        var needed = 3 * await CarriedAsync();
        var attempt = drawn > needed ? drawn : needed;

        // How long the store waits before it writes a commit to the disk, so that a fault can meet that moment.
        var writing = _random.Next(3) * 25;
        var connection = new NpgsqlConnectionStringBuilder(proxy.ConnectionString)
        {
            Timeout = ConnectSeconds,
            ApplicationName = _store,
            SslMode = plain ? SslMode.Disable : SslMode.Prefer,
            GssEncryptionMode = plain ? GssEncryptionMode.Disable : GssEncryptionMode.Prefer,
            Options = $"-c commit_delay={writing * 1000} -c commit_siblings=0" + (logging ? " -c log_min_duration_statement=0 -c log_parameter_max_length=0" : ""),
        }.ConnectionString;
        _provider = new WitnessProvider(new LatticePostgreSqlProvider(connection, _store), () => proxy.Forwarded,
            drawn, attempt + (2 * TimeSpan.FromSeconds(ConnectSeconds)) + Lag, direct, _store);
        var inputs = new EngineTestInputs { CheckpointBatchRoots = _random.Next(1, 8), DisableBackgroundMaintenance = true };
        (_faulted, _outlasted) = (false, 0);
        Note($"open, attempts of {attempt.TotalSeconds:0.#} s, {inputs.CheckpointBatchRoots} roots a save, {writing} ms a commit{(plain ? ", plain" : "")}");
        await OpenAsync(attempt, inputs);
        try
        {
            if (_writes.Count == 0)
            {
                await _refusal.InstallAsync();
            }

            for (var step = _random.Next(4, 9); step > 0; step--)
            {
                await StepAsync(proxy);
            }

            if (_random.Next(4) != 0)
            {
                await CheckpointAsync();
            }

            Note("close");
        }
        finally
        {
            await Record.ExceptionAsync(() => _master.CloseAsync().AsTask());
        }

        await _provider.RunningEndedAsync();
        await _provider.TokensFiredAsync();
        await JudgeCallsAsync();
        Count("calls looked for", _provider.Looked);
        Count("moves refused before their token fired", _provider.MovesRefused);
        Count("moves refused and ended by their token", _provider.MovesRefusedAtToken);
    }

    private async Task JudgeCallsAsync()
    {
        await _provider.LookAgainAsync();
        Assert.True(_provider.Violations.IsEmpty, string.Join("\n", _provider.Violations));
    }

    private Task OpenAsync(TimeSpan attempt, EngineTestInputs inputs) => UntilOpenAsync(async () =>
    {
        _master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = _provider,
            Schema = Blobs.Options(_provider).Schema,
            PersistenceAttemptTimeout = attempt,
            PersistenceRecoveryTimeout = TestWait.Bound,
            LeadershipCheckInterval = TimeSpan.FromDays(1),
            CheckpointAge = TimeSpan.FromDays(1),
        }, inputs);
        try
        {
            await _master.OpenAsync();
            return _master;
        }
        catch (Exception)
        {
            await _master.CloseAsync();
            throw;
        }
    });

    // A busy computer can take longer to connect than the short bound of the master's connection, and longer to free the
    // store than the close of the master before.
    private static async Task<T> UntilOpenAsync<T>(Func<Task<T>> open)
    {
        var began = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return await open();
            }
            catch (Exception) when (Stopwatch.GetElapsedTime(began) < TestWait.Bound)
            {
                // The next one may succeed.
            }
        }
    }

    // Writes, a checkpoint or both, met by one fault and by one refusal or none. Afterwards the network is as before, and
    // the next write and, when one failed, the next checkpoint succeed.
    private async Task StepAsync(NetworkProxy proxy)
    {
        var writes = _random.Next(10) < 8 ? Writes() : [];
        var checkpoint = writes.Count == 0 || _random.Next(6) == 0;
        var places = writes.Count == 0 || (checkpoint && _random.Next(2) == 0) ? RandomRefusal.OfCheckpoint : RandomRefusal.OfCommit;
        var place = _random.Next(2) == 0 ? places[_random.Next(places.Length)] : null;
        var row = _random.Next(3) == 0 ? _random.Next(1, 40) : _random.Next(1, 4);
        var bytes = writes.Sum(write => (long)write.Bytes) + (checkpoint ? _model.Values.Sum(value => (long)value.Bytes) : 0);
        var fault = (TransferFaultEnum)_random.Next(Enum.GetValues<TransferFaultEnum>().Length);
        var at = _random.Next(4) switch
        {
            0 => _random.NextInt64(8 * 1024),
            1 => bytes + _random.NextInt64(12 * 1024),
            _ => _random.NextInt64(bytes + 4096),
        };
        var moment = _random.Next(4);
        var atCommit = moment == 0 || (moment == 1 && fault == TransferFaultEnum.Cancel);
        var reply = moment != 1 || atCommit ? null : place is null || _random.Next(2) == 0 ? "COMMIT" : $"refused by {_store}";
        var pause = TimeSpan.FromMilliseconds(_random.Next(2) * _random.Next(30));
        var untilEnded = _random.Next(2) == 0;
        var healing = TimeSpan.FromMilliseconds(_random.Next(2500));
        var rate = (long)(64 * 1024 * Math.Pow(2, _random.Next(0, 8)));

        Note($"{string.Join(" and ", writes)}{(checkpoint ? " checkpoint" : "")}, refused at {place ?? "nothing"} {row}, " +
            $"{fault} {pause.TotalMilliseconds} ms after {(atCommit ? "the start of a COMMIT" : reply is null ? $"byte {at} of about {bytes}" : $"the reply '{reply}'")}, healed {(untilEnded ? "once the calls ended" : $"after {healing.TotalMilliseconds} ms")}" +
            (fault == TransferFaultEnum.Slow ? $", {rate} bytes a second" : ""));
        await _refusal.PlanAsync(place, row);

        _provider.Refusal = (call, fired) => ToldWhenRefused(call, place, fired);
        var expected = writes.Select(Expected).ToList();
        var repeats = writes.Select(write => write.Id is not null).ToList();
        var met = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var broken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var over = new CancellationTokenSource();

        // A session that an administrator ends is gone before the administrator hears of it, so the fault counts from its
        // beginning.
        void Meet()
        {
            met.TrySetResult();
            Thread.Sleep(pause);
            try
            {
                Break(proxy, fault, rate);
            }
            finally
            {
                broken.TrySetResult();
            }
        }

        if (reply is not null)
        {
            proxy.HoldRepliesFrom(reply);
        }
        else if (!atCommit)
        {
            proxy.AtByte(at, Meet);
        }

        var faulting = Task.Run(async () =>
        {
            if (atCommit ? await CommittingAsync(over.Token) : reply is not null && await HeldAsync(proxy, over.Token))
            {
                Meet();
            }

            await Task.WhenAny(met.Task, Task.Delay(Timeout.Infinite, over.Token));
            if (met.Task.IsCompleted)
            {
                await broken.Task;
                await Task.WhenAny(untilEnded && fault != TransferFaultEnum.Slow ? _provider.RunningEndedAsync() : Task.Delay(healing), Task.Delay(TestWait.Bound));
                Heal(proxy);
            }
        });

        var (unanswered, unsent, outlasted, changes) = (_provider.UnansweredLookups, _provider.Unsent, _provider.Outlasted, _provider.BaseChanges);

        // A caller does not wait for a checkpoint: it fails or not, and the next one has to succeed.
        var checkpointing = checkpoint ? Record.ExceptionAsync(() => _master.CheckpointAsync()).AsTask() : Task.FromResult<Exception?>(null);
        var told = await Task.WhenAll(writes.Select(SendAsync));
        var unsaved = await checkpointing;
        proxy.AtByte(0, null);
        await over.CancelAsync();
        await faulting;
        if (met.Task.IsCompleted)
        {
            await broken.Task;
        }

        proxy.HoldRepliesFrom("no reply holds this");
        Heal(proxy);

        // The engine gives up a call at the end of its attempt and goes on. What it reported, and what it changed, is known once
        // it has returned.
        await _provider.RunningEndedAsync();

        var refused = place is not null && await _refusal.RefusedAsync();
        var hit = met.Task.IsCompletedSuccessfully;
        Count(hit ? $"fault {fault}" : "no fault");
        Count(refused ? $"refused at {place}" : "not refused");
        Steps[^1] += $" => {(hit ? "met" : "not met")}, {(refused ? "refused" : "not refused")}, told [{string.Join(", ", told.Select(failure => failure is null ? "success" : (failure as LatticeException)?.Error.ToString() ?? failure.GetType().Name))}]" +
            (checkpoint ? $", checkpoint {unsaved?.GetType().Name ?? "saved"} {(unsaved as LatticeException)?.Error}" : "");

        // A repeat whose lookup got no answer is told Unavailable, whatever became of the operation, and repeats again. So is
        // a write whose attempt had passed before anything was sent.
        unanswered = _provider.UnansweredLookups - unanswered;
        unsent = _provider.Unsent - unsent;
        for (var index = 0; index < writes.Count; index++)
        {
            Judge(writes[index], expected[index], told[index],
                refused || (hit && fault == TransferFaultEnum.Cancel) || (repeats[index] && unanswered > 0) || unsent > 0);
        }

        await JudgeCallsAsync();

        // The store said no and nothing kept its word from the master, a full computer included.
        var undisturbed = !hit && _provider.Outlasted == outlasted;
        var heard = refused && undisturbed && reply is null && place is not "commit";
        Assert.True(!heard || told.Any(failure => failure is LatticeException { Error: LatticeErrorEnum.Unavailable }) ||
            unsaved is LatticeException { Error: LatticeErrorEnum.Unavailable }, "The store refused, and nobody was told.");
        _faulted |= hit;
        Assert.True(unsaved is null || refused || BaseMayHaveEnded, $"A checkpoint without a fault failed: {unsaved}");
        if (unsaved is null && undisturbed && _provider.BaseChanges > changes)
        {
            (_faulted, _outlasted) = (false, outlasted);
        }

        Assert.Equal(LatticeDatabaseStateEnum.Ready, _master.State);

        await _refusal.PlanAsync(null, 0);
        var next = NewWrite(_random.Next(Slots), 100);
        unsent = _provider.Unsent;
        var failure = await SendAsync(next);
        Judge(next, Expected(next), failure, mayBeRefused: _provider.Unsent > unsent);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, _master.State);
        if (unsaved is not null && _random.Next(2) == 0)
        {
            await CheckpointAsync();
        }
    }

    // What a call that the store refused at the place may be told, and whether its token has fired; null for a call that does
    // not change the place, and so cannot be refused there.
    private static LatticeErrorEnum[]? ToldWhenRefused(string call, string? place, bool fired) => (call.Split(' ')[0], place) switch
    {
        // An error of the COMMIT leaves the outcome open when the ROLLBACK after it gets no answer.
        ("commit", "commit") => [LatticeErrorEnum.Unavailable, LatticeErrorEnum.IndeterminateOutcome],
        ("commit", "control" or "receipts" or "journal") => [LatticeErrorEnum.Unavailable],

        // The commit of a confirmation changes nothing. Refused, it leaves open what the session sent before it.
        ("confirmation", "control") => [LatticeErrorEnum.IndeterminateOutcome],

        // A move returns at its token, also when the driver has just read its refusal. A save returns with the driver.
        ("move", "position") when fired => [LatticeErrorEnum.Unavailable, LatticeErrorEnum.IndeterminateOutcome],
        ("save" or "move", "base" or "position") => [LatticeErrorEnum.Unavailable],
        _ => null,
    };

    // Until the store executes the COMMIT of a call of the step, or the step is over.
    private async Task<bool> CommittingAsync(CancellationToken over)
    {
        await using var connection = new NpgsqlConnection(direct);
        await SystemPort.AskAsync(() => connection.OpenAsync(CancellationToken.None));
        await using var find = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT FROM pg_stat_activity WHERE application_name = '{_store}' AND state = 'active' AND query = 'COMMIT')", connection);
        while (!over.IsCancellationRequested)
        {
            if (await find.ExecuteScalarAsync(CancellationToken.None) is true)
            {
                return true;
            }

            await Task.Delay(1, CancellationToken.None);
        }

        return false;
    }

    private static async Task<bool> HeldAsync(NetworkProxy proxy, CancellationToken over)
    {
        while (proxy.HeldReplies == 0 && !over.IsCancellationRequested)
        {
            await Task.Delay(1, CancellationToken.None);
        }

        return proxy.HeldReplies > 0;
    }

    // The first one or two may meet a connection of the base that a fault ended, and others a disk that is slow for seconds:
    // the commits of a busy computer were seen to take more than an attempt of a second for seven seconds.
    private async Task CheckpointAsync()
    {
        var began = Stopwatch.GetTimestamp();
        while (true)
        {
            Note("checkpoint");
            var changes = _provider.BaseChanges;
            var failure = await Record.ExceptionAsync(() => _master.CheckpointAsync());
            if (failure is null)
            {
                if (_provider.BaseChanges > changes)
                {
                    (_faulted, _outlasted) = (false, _provider.Outlasted);
                }

                return;
            }

            await _provider.RunningEndedAsync();
            Steps[^1] += $" => {(failure as LatticeException)?.Error.ToString() ?? failure.GetType().Name}. {await SessionsAsync()}";
            if (Stopwatch.GetElapsedTime(began) >= TestWait.Bound)
            {
                Assert.Fail($"No checkpoint succeeded in {TestWait.Bound.TotalSeconds} s, and the path now takes {(await CarriedAsync()).TotalSeconds:0.0} s for a statement. The last failed with {failure}");
            }
        }
    }

    // How long the path takes for the payload of one statement, which is the most a call sends without a report of progress.
    private async Task<TimeSpan> CarriedAsync()
    {
        await using var connection = new NpgsqlConnection(direct);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var send = new NpgsqlCommand("SELECT length($1)", connection) { Parameters = { new() { Value = new byte[Transfer.LargeGroupBytes] } } };
        var began = Stopwatch.GetTimestamp();
        await send.ExecuteScalarAsync();
        return Stopwatch.GetElapsedTime(began);
    }

    private void Break(NetworkProxy proxy, TransferFaultEnum fault, long rate)
    {
        switch (fault)
        {
            case TransferFaultEnum.Cut:
                proxy.Cut();
                break;
            case TransferFaultEnum.Silence:
                proxy.StopReceiving();
                proxy.HoldReplies();
                break;
            case TransferFaultEnum.Deaf:
                proxy.StopReceiving();
                break;
            case TransferFaultEnum.Mute:
                proxy.HoldReplies();
                break;
            case TransferFaultEnum.Slow:
                proxy.BytesPerSecond = rate;
                break;
            case TransferFaultEnum.EndLeader:
                AdministerLeader("pg_terminate_backend(pid, 10000)", "AND pid IN (SELECT pid FROM pg_locks WHERE locktype = 'advisory')");
                break;
            case TransferFaultEnum.EndSessions:
                AdministerLeader("pg_terminate_backend(pid, 10000)", "");
                break;
            case TransferFaultEnum.Cancel:
                AdministerLeader("pg_cancel_backend(pid)", "");
                break;
            case TransferFaultEnum.Token:
                _provider.FireTokens();
                break;
        }
    }

    // On the thread of the proxy, so that the server has been given exactly the bytes of the step.
    private void AdministerLeader(string call, string which)
    {
        using var connection = new NpgsqlConnection(direct);
        SystemPort.AskAsync(() => connection.OpenAsync()).GetAwaiter().GetResult();
        using var command = new NpgsqlCommand(
            $"SELECT {call} FROM pg_stat_activity WHERE application_name = '{_store}' AND datname = current_database() {which}", connection);
        command.ExecuteNonQuery();
    }

    private static void Heal(NetworkProxy proxy)
    {
        proxy.BytesPerSecond = null;
        proxy.Restore();
        proxy.ReleaseReplies();
    }

    // One to four writes of different values. The first goes alone and the others form a group behind it, so they share
    // the size of the step.
    private List<Write> Writes()
    {
        var bytes = _random.Next(8) switch
        {
            0 => _random.Next(1, 50_000),
            1 or 2 or 3 => Transfer.LargeGroupBytes - _random.Next(1, 100_000),
            4 or 5 => Transfer.LargeGroupBytes + _random.Next(0, 100_000),
            _ => _random.Next(Transfer.LargeGroupBytes, 3 * Transfer.LargeGroupBytes),
        };
        var count = _random.Next(2) == 0 ? 1 : _random.Next(2, Slots + 1);
        var writes = new List<Write>();
        foreach (var slot in Enumerable.Range(0, Slots).OrderBy(_ => _random.Next()).Take(count).ToArray())
        {
            var earlier = _writes.Where(write => write.Slot == slot && write.Id is not null).ToList();
            writes.Add(earlier.Count > 0 && _random.Next(5) == 0
                ? earlier[_random.Next(earlier.Count)]
                : NewWrite(slot, count == 1 ? bytes : writes.Count == 0 ? 1000 : bytes / (count - 1)));
        }

        return writes;
    }

    private Write NewWrite(int slot, int bytes)
    {
        var changes = new List<(ChangeEnum Change, long Id, int Seed, int Bytes)>();
        var parts = _random.Next(1, 5);
        for (var part = 0; part < parts; part++)
        {
            var id = (slot * 10L) + part;
            var change = _random.Next(12) switch
            {
                0 when _model.ContainsKey(id) => ChangeEnum.Delete,
                1 => ChangeEnum.Insert,
                _ => ChangeEnum.Upsert,
            };
            changes.Add((change, id, ++_values, Math.Max(1, bytes / parts)));
        }

        var write = new Write(slot, changes);
        _writes.Add(write);
        return write;
    }

    // What the write does to the values of its slot, which no other write of the step changes: null when it is rejected.
    private Dictionary<long, (int Seed, int Bytes)?>? Expected(Write write)
    {
        var after = new Dictionary<long, (int Seed, int Bytes)?>();
        foreach (var (change, id, value, bytes) in write.Changes)
        {
            if (change == ChangeEnum.Insert && _model.ContainsKey(id))
            {
                return null;
            }

            after[id] = change == ChangeEnum.Delete ? null : (value, bytes);
        }

        return after;
    }

    private async Task<Exception?> SendAsync(Write write)
    {
        var blobs = _master.Set("Blob");
        using var batch = _master.CreateWriteBatch();
        foreach (var (change, id, value, bytes) in write.Changes)
        {
            switch (change)
            {
                case ChangeEnum.Delete:
                    batch.Delete("Blob", id);
                    break;
                case ChangeEnum.Insert:
                    batch.Insert(Blob(blobs, id, value, bytes));
                    break;
                default:
                    batch.Upsert(Blob(blobs, id, value, bytes));
                    break;
            }
        }

        try
        {
            if (write.Id is { } repeated)
            {
                _provider.Repeats(repeated);
            }

            var result = write.Id is { } id ? await batch.CommitAsync(id) : await batch.CommitAsync();
            write.Id = result.OperationId;
            return null;
        }
        catch (Exception error)
        {
            write.Id ??= (error as LatticeException)?.OperationId;
            return error;
        }
    }

    // Holds what a write was told against what it may be told, and takes it into the model. A repeat of an operation
    // that has an outcome gets that outcome and changes nothing.
    private void Judge(Write write, Dictionary<long, (int Seed, int Bytes)?>? expected, Exception? failure, bool mayBeRefused)
    {
        var error = (failure as LatticeException)?.Error;
        Count(failure is null ? "success" : error?.ToString() ?? failure.GetType().Name);

        if (error == LatticeErrorEnum.Unavailable && mayBeRefused)
        {
            write.Told = write.Told is ToldEnum.Committed or ToldEnum.Rejected ? write.Told : ToldEnum.Refused;
            return;
        }

        var rejected = write.Told == ToldEnum.Rejected || (write.Told != ToldEnum.Committed && expected is null);
        if (rejected)
        {
            Assert.True(error == LatticeErrorEnum.DuplicateKey, $"The write {write} was to be rejected and was told {failure?.ToString() ?? "success"}");
            write.Told = ToldEnum.Rejected;
            return;
        }

        Assert.True(failure is null, $"The write {write} was told {failure}");
        if (write.Told == ToldEnum.Committed)
        {
            Count("repeat of a committed write");
            return;
        }

        write.Told = ToldEnum.Committed;
        foreach (var (id, value) in expected!)
        {
            if (value is { } stored)
            {
                _model[id] = stored;
            }
            else
            {
                _model.Remove(id);
            }
        }
    }

    // The store as the next master loads it, by value and by operation, and its own count of both.
    private async Task VerifyAsync()
    {
        Note("verify");
        await using (var reopened = await UntilOpenAsync(() => LatticeDatabase.OpenAsync(Blobs.Options(new LatticePostgreSqlProvider(direct, _store), TestWait.Bound)).AsTask()))
        {
            var blobs = reopened.Set("Blob");
            Assert.Equal(_model.Keys.Order(), blobs.Enumerate().Select(blob => blob.Get<long>("Id")).Order());
            foreach (var (id, (value, bytes)) in _model)
            {
                Assert.True(Data(value, bytes).AsSpan().SequenceEqual(blobs.Get(id)!.Get<byte[]>("Data")), $"The value {id} is not the one written last.");
            }

            foreach (var write in _writes.Where(write => write.Id is not null))
            {
                var state = (await reopened.GetOperationStatusAsync(write.Id!.Value)).State;
                Assert.True(state == write.Told switch
                {
                    ToldEnum.Committed => LatticeOperationStateEnum.Committed,
                    ToldEnum.Rejected => LatticeOperationStateEnum.Rejected,
                    _ => LatticeOperationStateEnum.Unknown,
                }, $"The write {write} was told {write.Told} and is {state}.");
            }
        }

        var committed = _writes.Count(write => write.Told == ToldEnum.Committed);
        var rejected = _writes.Count(write => write.Told == ToldEnum.Rejected);
        Assert.Equal($"{committed} {committed} {rejected}", await RunAsync($"""
            SELECT concat((SELECT sequence FROM {_store}.control), ' ', count(sequence), ' ', count(*) FILTER (WHERE sequence IS NULL)) FROM {_store}.receipts
            """));
    }

    // The sessions of the master in the store, how old their transactions are and whom they wait for.
    private async Task<object?> SessionsAsync() => await RunAsync($"""
        SELECT 'Sessions: ' || string_agg(format('%s %s for %s, %s %s, blocked by %s, %s', pid, state, clock_timestamp() - xact_start, wait_event_type,
            wait_event, pg_blocking_pids(pid), left(regexp_replace(query, '\s+', ' ', 'g'), 60)), '; ')
        FROM pg_stat_activity WHERE application_name = '{_store}'
        """);

    private async Task<object?> RunAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(direct);
        await SystemPort.AskAsync(() => connection.OpenAsync());
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    private void Note(string step) => Steps.Add($"{_clock.Elapsed.TotalSeconds:F1} s: {step}");

    private void Count(string what, int times = 1) => Seen[what] = Seen.GetValueOrDefault(what) + times;

    private static LatticeRecord Blob(ILatticeSet blobs, long id, int seed, int bytes) =>
        new(blobs.EntityType) { ["Id"] = id, ["Data"] = Data(seed, bytes) };

    private static byte[] Data(int seed, int bytes)
    {
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        return data;
    }

    private sealed class Write(int slot, List<(ChangeEnum Change, long Id, int Seed, int Bytes)> changes)
    {
        public int Slot { get; } = slot;

        public List<(ChangeEnum Change, long Id, int Seed, int Bytes)> Changes { get; } = changes;

        public LatticeOperationId? Id { get; set; }

        public ToldEnum Told { get; set; }

        public int Bytes => Changes.Sum(change => change.Change == ChangeEnum.Delete ? 0 : change.Bytes);

        public override string ToString() => $"{(Told == ToldEnum.Nothing ? "" : $"repeat of {Told} ")}{string.Join("+", Changes.Select(change => $"{change.Change} {change.Id}:{change.Bytes}"))}";
    }
}
