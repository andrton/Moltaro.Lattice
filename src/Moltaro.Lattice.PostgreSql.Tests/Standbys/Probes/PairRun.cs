using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.PostgreSql.Tests.Failures;
using Moltaro.Lattice.PostgreSql.Tests.Failures.Progress;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Diagnostics;
using Npgsql;

namespace Moltaro.Lattice.PostgreSql.Tests.Standbys.Probes;

// Writers of one store on a pair of servers whose standby, network, sessions and first server fail in a random order, until the
// standby is promoted and the writers go on there. A master that faulted is replaced by a new one, as an application does.
// Afterwards the promoted server alone is asked, and what every caller was told has to be true there. The seed decides the
// order and the length of the faults, not which statement each meets.
internal sealed class PairRun(int seed)
{
    private const int Writers = 6;
    private const string Store = "random_pair";

    // The IDs of one writer. It replaces the entity of the first one again and again, and inserts the others.
    private const long Stride = 1_000_000;

    private readonly Random _random = new(seed);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<ToldWrite> _writes = new();
    private readonly ConcurrentQueue<string> _broken = new();
    private readonly ConcurrentDictionary<LatticeOperationId, bool> _submitted = new();
    private readonly ConcurrentQueue<string> _steps = new();
    private readonly ConcurrentDictionary<string, int> _counted = new();
    private readonly CancellationTokenSource _over = new();

    private StreamingPair _pair = null!;
    private NetworkProxy _proxy = null!;
    private LatticeDatabaseOptions _options = null!;
    private volatile ILatticeDatabase? _master;
    private bool _away;

    public string Steps => string.Join("\n", _steps);

    public string Counted => string.Join(", ", _counted.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value}"));

    public async Task PlayAsync()
    {
        await using var pair = await StreamingPair.StartAsync();
        _pair = pair;
        await pair.RequireAsync(StreamingPair.StandbyName);
        await pair.UntilSynchronousAsync();
        await using var proxy = new NetworkProxy(pair.First.ConnectionString);
        _proxy = proxy;
        _options = Options();
        _master = await OpenAsync(_options) ?? throw new InvalidOperationException("The first open failed.");
        Task[] running = [KeepOpenAsync(), ShowAsync(), .. Enumerable.Range(0, Writers).Select(WriteAsync)];
        var failure = await Record.ExceptionAsync(async () =>
        {
            for (var step = _random.Next(5, 10); step > 0; step--)
            {
                await DisturbAsync();
            }

            await FailOverAsync();
        });
        await _over.CancelAsync();
        var ended = await Record.ExceptionAsync(() => Task.WhenAll(running).WaitAsync(2 * TestWait.Bound));
        var closed = await Record.ExceptionAsync(() => CloseAsync(_master));
        Assert.True(failure is null && ended is null && closed is null,
            $"The run did not come to its end: {failure}\n{ended}\n{closed}\n{string.Join("\n", _broken)}");
        await VerifyAsync();
        Assert.True(_broken.IsEmpty, string.Join("\n", _broken));
    }

    private LatticeDatabaseOptions Options()
    {
        var primary = _random.Next(2) == 0;
        var plain = _random.Next(2) == 0;
        var attempt = TimeSpan.FromSeconds(_random.Next(2, 4));
        var recovery = TimeSpan.FromSeconds(_random.Next(3) == 0 ? 3 : 45);
        var connection = new NpgsqlConnectionStringBuilder(_pair.ConnectionString(primary, _proxy))
        {
            Timeout = 1,
            ApplicationName = Store,
            SslMode = plain ? SslMode.Disable : SslMode.Prefer,
            GssEncryptionMode = GssEncryptionMode.Disable,
        };
        Note($"attempts of {attempt.TotalSeconds} s, recovery {recovery.TotalSeconds} s{(primary ? ", primary" : "")}{(plain ? ", plain" : "")}");
        var provider = new LatticePostgreSqlProvider(connection.ConnectionString, Store);
        return new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = provider,
            Schema = Blobs.Options(provider).Schema,
            OpenTimeout = TimeSpan.FromSeconds(5),
            PersistenceAttemptTimeout = attempt,
            PersistenceRecoveryTimeout = recovery,
            LeadershipCheckInterval = TimeSpan.FromMilliseconds(500),
            CheckpointAge = TimeSpan.FromMilliseconds(300),
            OperationSubmitting = id => _submitted[id] = true,
        };
    }

    // One absence of the standby or none, and up to three faults in it.
    private async Task DisturbAsync()
    {
        await Task.Delay(_random.Next(100, 900));
        if (_random.Next(4) != 0)
        {
            await LeaveAsync();
        }

        for (var fault = _random.Next(_away ? 0 : 1, 4); fault > 0; fault--)
        {
            await Task.Delay(_random.Next(700));
            await MeetAsync((PairFaultEnum)_random.Next(Enum.GetValues<PairFaultEnum>().Length));
        }

        await Task.Delay(_random.Next(2500));
        if (_away)
        {
            await _pair.StartReceivingAsync();
            _away = false;
            Note("the standby is back");
        }
    }

    private async Task LeaveAsync()
    {
        if (!_away)
        {
            await _pair.StopReceivingAsync();
            _away = true;
            Note("the standby is away");
        }
    }

    private async Task MeetAsync(PairFaultEnum fault)
    {
        Count($"fault {fault}");
        Note($"{fault}");
        var lasting = TimeSpan.FromMilliseconds(_random.Next(100, 3500));
        switch (fault)
        {
            case PairFaultEnum.Cancel:
                for (var again = _random.Next(1, 20); again > 0; again--)
                {
                    await AdministerAsync("pg_cancel_backend(pid)", "");
                    await Task.Delay(_random.Next(30));
                }

                break;
            case PairFaultEnum.EndSessions:
                await AdministerAsync("pg_terminate_backend(pid)", "");
                break;
            case PairFaultEnum.EndLeader:
                await AdministerAsync("pg_terminate_backend(pid)", "AND pid IN (SELECT pid FROM pg_locks WHERE locktype = 'advisory')");
                break;
            case PairFaultEnum.Cut:
                _proxy.Cut();
                await Task.Delay(lasting);
                _proxy.Restore();
                break;
            case PairFaultEnum.Mute:
                _proxy.HoldReplies();
                await Task.Delay(lasting);
                _proxy.ReleaseReplies();
                break;
            case PairFaultEnum.Deaf:
                _proxy.StopReceiving();
                await Task.Delay(lasting);
                _proxy.Restore();
                break;
            case PairFaultEnum.Late:
                _proxy.Stall();
                await Task.Delay(lasting / 4);
                _proxy.Restore();
                await Task.Delay(lasting);
                await _proxy.ReleaseAsync();
                break;
            case PairFaultEnum.Restart:
                await _pair.First.KillAsync();
                await Task.Delay(lasting / 4);
                await _pair.First.StartAgainAsync();
                break;
            case PairFaultEnum.OtherName:
                await _pair.RequireAsync("nobody");
                await Task.Delay(lasting);
                await _pair.RequireAsync(StreamingPair.StandbyName);
                break;
            case PairFaultEnum.HeldReplay:
                await _pair.HoldReplayAsync();
                await Task.Delay(lasting);
                await _pair.ReleaseReplayAsync();
                break;
            default:
                if (await OpenAsync(_options) is { } next)
                {
                    Note("another master has the store");
                    await TakeOverAsync(next);
                }

                break;
        }

        Note($"{fault} is over");
    }

    // The first server is lost, or left alone beside the promoted one. Later it may come back as it was.
    private async Task FailOverAsync()
    {
        await Task.Delay(_random.Next(300, 1500));
        var alone = _random.Next(3) == 0;
        if (alone || _random.Next(2) == 0)
        {
            await LeaveAsync();
            await Task.Delay(_random.Next(1500));
        }

        if (!alone)
        {
            await _pair.First.KillAsync();
            Note("the first server is lost");
            await Task.Delay(_random.Next(1500));
        }

        await _pair.PromoteAsync();
        Note("the standby is promoted");
        if (alone)
        {
            await Task.Delay(_random.Next(3000));
            await _pair.First.KillAsync();
            Note("the first server is lost");
        }

        await UntilWritingAsync();
        if (_random.Next(2) == 0)
        {
            return;
        }

        await _pair.First.StartAgainAsync();
        Note("the first server is back as it was");
        await _pair.Second.ExecuteAsync(Administered("pg_terminate_backend(pid)", ""));
        await Task.Delay(_random.Next(500, 4000));
        await _pair.First.KillAsync();
        Note("the first server is lost again");
        await UntilWritingAsync();
    }

    // Until writes that began after this call have succeeded.
    private async Task UntilWritingAsync()
    {
        var before = _writes.Count;
        await Eventually.HoldsAsync(() => _writes.Skip(before + Writers).Count(write => write.Shown) >= 10,
            () => $"The writers do not go on. The master is {_master?.State}, {PoolWatch.Describe()}.", 2 * TestWait.Bound);
        Note("the writers go on");
    }

    private Task AdministerAsync(string call, string which) => _pair.First.ExecuteAsync(Administered(call, which));

    private static string Administered(string call, string which) =>
        $"SELECT {call} FROM pg_stat_activity WHERE application_name = '{Store}' AND pid <> pg_backend_pid() {which}";

    // An open that fails says that it may be repeated, and nothing else.
    private async Task<ILatticeDatabase?> OpenAsync(LatticeDatabaseOptions options)
    {
        try
        {
            var master = await LatticeDatabase.OpenAsync(options);
            Count("opened");
            return master;
        }
        catch (Exception error)
        {
            Count("refused opens");
            if (error is not LatticeException { Error: LatticeErrorEnum.Unavailable })
            {
                _broken.Enqueue($"{_clock.Elapsed.TotalSeconds:F2} s: an open failed with {error}");
            }

            return null;
        }
    }

    private async Task KeepOpenAsync()
    {
        while (!_over.IsCancellationRequested)
        {
            if (_master is not { State: LatticeDatabaseStateEnum.Ready })
            {
                Note($"the master is {_master?.State}");
                if (await OpenAsync(_options) is { } next)
                {
                    Note("a new master is open");
                    await TakeOverAsync(next);
                }
            }

            await Task.Delay(50);
        }
    }

    private async Task TakeOverAsync(ILatticeDatabase next) => await CloseAsync(Interlocked.Exchange(ref _master, next));

    // It reports a store that ended before it.
    private static async Task CloseAsync(ILatticeDatabase? master)
    {
        if (master is not null)
        {
            await Eventually.EndsAsync(master.CloseAsync().AsTask());
        }
    }

    // One write after another: a replacement of the same entity, one or two new entities, or a large new one. Half of those whose
    // outcome is unknown, and some of those that were refused, are sent again with their ID until an answer comes.
    private async Task WriteAsync(int writer)
    {
        var random = new Random((seed * 100) + writer);
        for (var value = 1L; !_over.IsCancellationRequested; value++)
        {
            var kind = random.Next(24);
            long[] ids = kind < 8 ? [writer * Stride] : kind < 14 ? [Id(value), Id(value) + 1] : [Id(value)];
            var write = new ToldWrite(writer, ids, value, kind == 23 ? Transfer.LargeGroupBytes * 3 / 2 : random.Next(8, 2000));
            _writes.Enqueue(write);
            for (var repeat = 0; repeat < 200; repeat++)
            {
                await SendAsync(write);
                if (write.Shown || write.Operation is null || _over.IsCancellationRequested || (repeat == 0 && random.Next(2) == 0))
                {
                    break;
                }

                await Task.Delay(random.Next(100));
            }

            await Task.Delay(random.Next(30));
        }

        long Id(long value) => (writer * Stride) + (10 * value);
    }

    private async Task SendAsync(ToldWrite write)
    {
        if (_master is not { } master)
        {
            return;
        }

        var replaces = write.Ids[0] % Stride == 0;
        LatticeOperationId? operation = null;
        var failure = await Record.ExceptionAsync(async () =>
        {
            var blobs = master.Set("Blob");
            using var batch = master.CreateWriteBatch();
            foreach (var id in write.Ids)
            {
                var data = new byte[write.Bytes];
                BinaryPrimitives.WriteInt64LittleEndian(data, write.Value);
                var record = new LatticeRecord(blobs.EntityType) { ["Id"] = id, ["Data"] = data };
                if (replaces)
                {
                    batch.Upsert(record);
                }
                else
                {
                    batch.Insert(record);
                }
            }

            operation = (write.Operation is { } repeated ? await batch.CommitAsync(repeated) : await batch.CommitAsync()).OperationId;
        });
        write.Tell(_clock.Elapsed, operation, failure);
        Count(failure is null ? "success" : (failure as LatticeException)?.Error.ToString() ?? failure.GetType().Name);
        if (failure is not null and not ObjectDisposedException
            and not LatticeException { Error: LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome })
        {
            // The key of an insert is that of no other write, so a duplicate is the write itself, run without its receipt.
            _broken.Enqueue($"{_clock.Elapsed.TotalSeconds:F2} s: {write}, failed with {failure}");
        }
    }

    // Asks for writes of a moment ago by their operation ID, and reads some of the entities.
    private async Task ShowAsync()
    {
        var random = new Random(-seed);
        while (!_over.IsCancellationRequested)
        {
            await Task.Delay(random.Next(10));
            var writes = _writes.ToArray();
            if (_master is not { } master || writes.Length == 0)
            {
                continue;
            }

            var write = writes[Math.Max(0, writes.Length - random.Next(1, 40))];
            await Record.ExceptionAsync(async () =>
            {
                if (random.Next(4) != 0)
                {
                    var data = master.Set("Blob").Get(write.Ids[^1])?.Get<byte[]>("Data");
                    if (data is not null && BinaryPrimitives.ReadInt64LittleEndian(data) == write.Value && !write.Shown)
                    {
                        write.Show(_clock.Elapsed, "read");
                        Count("read before its answer");
                    }
                }
                else if (write.Operation is { } id)
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var state = (await master.GetOperationStatusAsync(id, limit.Token)).State;
                    Count($"status {state}");
                    if (state == LatticeOperationStateEnum.Committed && !write.Shown)
                    {
                        write.Show(_clock.Elapsed, "status Committed");
                    }
                }
            });
        }
    }

    private async Task VerifyAsync()
    {
        Note("verify");
        ILatticeDatabase? reopened = null;
        var provider = new LatticePostgreSqlProvider(_pair.Second.ConnectionString, Store);
        await Eventually.HoldsAsync(async _ => (reopened = await OpenAsync(Blobs.Options(provider, TestWait.Bound))) is not null, "The promoted store does not open.");
        await using var master = reopened!;
        var stored = master.Set("Blob").Enumerate()
            .ToDictionary(blob => blob.Get<long>("Id"), blob => BinaryPrimitives.ReadInt64LittleEndian(blob.Get<byte[]>("Data")));
        foreach (var write in _writes)
        {
            var state = write.Operation is { } id ? (await master.GetOperationStatusAsync(id)).State : LatticeOperationStateEnum.Unknown;
            var held = write.Ids.Count(each => stored.GetValueOrDefault(each) == write.Value);
            var found = $"{write}; the promoted server holds {held} of its entities and says {state}";
            Break(write.Shown && state != LatticeOperationStateEnum.Committed, $"Told as done and not there: {found}");
            Break(write.OnlyRefused && state != LatticeOperationStateEnum.Unknown, $"Told as refused and there: {found}");
            if (write.Ids[0] % Stride != 0 && (write.Operation is not null || write.OnlyRefused))
            {
                Break(held != (state == LatticeOperationStateEnum.Committed ? write.Ids.Length : 0), $"The entities are not those of the outcome: {found}");
            }
        }

        // Of the writes that replace the entity of a writer, one after another, the last one that ran is what is stored.
        foreach (var writer in _writes.Where(write => write.Ids[0] % Stride == 0).GroupBy(write => write.Ids[0]))
        {
            var last = 0L;
            foreach (var write in writer)
            {
                if (write.Operation is { } id && (await master.GetOperationStatusAsync(id)).State == LatticeOperationStateEnum.Committed)
                {
                    last = Math.Max(last, write.Value);
                }
            }

            var held = stored.GetValueOrDefault(writer.Key);
            Break(held != last, $"The entity {writer.Key} has the value {held}, and the last write that ran gave it {last}: {writer.FirstOrDefault(write => write.Value == held)}");
        }

        // Every write that ran has one receipt, also one whose call was ended by a close and told no operation ID.
        var committed = 0;
        foreach (var id in _submitted.Keys)
        {
            committed += (await master.GetOperationStatusAsync(id)).State == LatticeOperationStateEnum.Committed ? 1 : 0;
        }

        var counted = await _pair.Second.AskAsync<string>($"""
            SELECT concat((SELECT sequence FROM {Store}.control), ' ', count(sequence), ' ', count(*) FILTER (WHERE sequence IS NULL)) FROM {Store}.receipts
            """);
        Break(counted != $"{committed} {committed} 0", $"The store counts '{counted}' (sequence, receipts of success, of refusal), and {committed} writes ran.");
    }

    private void Break(bool broken, string what)
    {
        if (broken)
        {
            _broken.Enqueue(what);
        }
    }

    private void Note(string step) => _steps.Enqueue($"{_clock.Elapsed.TotalSeconds:F2} s: {step}");

    private void Count(string what) => _counted.AddOrUpdate(what, 1, (_, before) => before + 1);
}
