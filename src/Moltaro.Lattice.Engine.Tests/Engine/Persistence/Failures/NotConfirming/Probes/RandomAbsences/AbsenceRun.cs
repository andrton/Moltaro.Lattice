using System.Collections.Concurrent;
using System.Diagnostics;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.Engine.Writes.Calls;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming.Probes.RandomAbsences;

// A Durable master with a child, and a second child whose link breaks, on a store whose standby comes and goes as a seed
// says. Only the driver moves the clocks, one step each time the master has armed a timer since the last one, so that a
// step is at least one attempt of the master, which no step cuts short (PassAsync). The store is never away in silence for a
// whole window, which would end the master.
internal sealed class AbsenceRun : IAsyncDisposable
{
    private const int Keys = 10;
    private const long FirstCounter = 1_000;
    private const int Counters = 2;

    // Steps in which the store can be silent, and those in which it answers afterwards.
    private const int Silence = 3;
    private const int Answering = 6;

    // How many notes of the calls to the store a failure tells.
    private const int LastNotes = 60;

    private readonly StoreWithStandby _store = new();
    private readonly ConcurrentQueue<RandomWrite> _writes = new();
    private readonly ConcurrentQueue<(RandomWrite Write, LatticeOperationStateEnum State, ulong? Position)> _statuses = new();
    private readonly ConcurrentQueue<(string Node, RandomWrite Write, long Key, int? Count, ulong? Told)> _reads = new();
    private readonly ConcurrentQueue<string> _log = new();

    // The last calls to the store that had their thread and, behind each, what the store was asked and said, with their steps.
    // One given up before it had its thread is followed by nothing. No more are kept, since every assertion of the run makes its
    // message, whether it fails or not.
    private readonly ConcurrentQueue<string> _calls = new();
    private readonly AsyncLocal<RandomWrite?> _submitted = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Random _chaos;
    private readonly int _seed;
    private readonly TimeSpan _attempt;
    private readonly TimeSpan _generationStep;

    // Held over a look at whether the standby flickers and the change of the store that follows from it, and over each
    // choice of the driver: a call of the master must not lose the standby once more after it was returned for good, nor
    // return it once it is away. Taken before _chaos; nothing is awaited under it.
    private readonly Lock _changing = new();

    // Under _changing: whether the standby flickers, and how often it was asked for meanwhile.
    private bool _flickers;
    private int _asked;

    private volatile bool _silent;
    private volatile bool _away;
    private int _counts;
    private int _steps;
    private int _nextChange;
    private int _arms;
    private EngineDatabase _master = null!;
    private EngineDatabase _child = null!;
    private EngineDatabase _returning = null!;
    private ReturningLink _link = null!;

    private AbsenceRun(int seed)
    {
        _seed = seed;
        _chaos = new Random(seed);

        // A wait for the store that ends while a told group keeps it busy, or never; IDs that stay fresh, or expire.
        _attempt = seed % 2 == 0 ? TimeSpan.FromSeconds(5) : TimeSpan.FromHours(1);
        _generationStep = seed % 4 < 2 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(20);
        var (confirming, looking, committing) = (_store.Provider.Confirming!, _store.Provider.LookingUp!, _store.Provider.Committing!);

        // While the standby flickers, every third question is confirmed and the next call finds the standby gone again.
        _store.Provider.Confirming = async token =>
        {
            lock (_changing)
            {
                if (_flickers && ++_asked % 3 == 0)
                {
                    _store.ReturnStandby();
                }
            }

            try
            {
                var leads = await confirming(token);
                Note(leads ? "question confirmed" : "question lost");
                return leads;
            }
            catch (LatticeException failure)
            {
                Note($"question {failure.Error}");
                throw;
            }
        };
        _store.Provider.LookingUp = token =>
        {
            Note("lookup");
            Flicker(disconnects: true);
            return looking(token);
        };
        _store.Provider.Committing = token =>
        {
            Note("commit");
            Flicker(disconnects: false);
            return committing(token);
        };
        _store.Provider.Saving = (_, _) => SaveAsync();
        _store.Provider.Moving = _ => SaveAsync();
    }

    public static async Task<AbsenceRun> OpenAsync(int seed)
    {
        var run = new AbsenceRun(seed);
        try
        {
            await run.OpenAsync();
            return run;
        }
        catch
        {
            await run.DisposeAsync();
            throw;
        }
    }

    // Writers on every node while the store changes for so many steps, and then until each has its last answer. After that
    // one more write through each node, which nothing can refuse any more.
    public async Task RunAsync(int steps)
    {
        EngineDatabase[] nodes = [_master, _master, _master, _child, _child, _returning, _returning];
        var writers = nodes.Select((node, writer) => Task.Run(() => WriteAsync(node, new Random((_seed * 100) + writer)))).ToArray();
        var checkpoints = Task.Run(CheckpointAsync);
        var ended = Task.WhenAll(writers);
        while (_steps < steps && !ended.IsCompleted)
        {
            if (_steps >= _nextChange)
            {
                Change();
            }

            await StepAsync(ended);
        }

        await _stop.CancelAsync();
        Confirm();
        var waited = Stopwatch.StartNew();
        while (!ended.IsCompleted)
        {
            Assert.True(waited.Elapsed < Bound, $"A writer had no answer {waited.Elapsed} after the standby was back. {Describe()}");
            await StepAsync(ended);
        }

        await ended;
        await checkpoints.WaitAsync(Bound);
        await ExpectTakenAsync();
        await Eventually.HoldsAsync(() => _master.Counters.QueuedWrites == 0, () => $"{_master.Counters.QueuedWrites} writes never left the master. {Describe()}");
        await ExpectLocksFreeAsync(nodes);
    }

    public async Task ExpectAgreementAsync()
    {
        Assert.False(_store.Provider.CameOutOfSequence, $"A commit did not begin where the store ended. {Describe()}");
        var written = _writes.Where(write => write.Id.IsValid).ToDictionary(write => write.Id);
        var journal = _store.Provider.Journal.OrderBy(entry => entry.Sequence).ToList();
        var positions = new Dictionary<LatticeOperationId, ulong>();
        foreach (var entry in journal)
        {
            Assert.True(positions.TryAdd(entry.OperationId, entry.Sequence), $"The store holds a write twice: {written.GetValueOrDefault(entry.OperationId)}. {Describe()}");
            Assert.True(written.ContainsKey(entry.OperationId), $"The store holds a write nobody was told of, at {entry.Sequence}. {Describe()}");
        }

        foreach (var write in _writes)
        {
            ExpectTold(write, positions);
        }

        ExpectStatuses(positions);
        ExpectReads(journal.ToDictionary(entry => entry.Sequence, entry => written[entry.OperationId]));
        var state = Replay(journal.Select(entry => written[entry.OperationId]));
        ExpectState(_master, state, "the master");
        foreach (var child in new[] { _child, _returning })
        {
            await child.WaitForPositionAsync(_master.Position, Bound).AsTask().WaitAsync(Bound);
            ExpectState(child, state, "a child");
        }

        await CloseAsync();
        await using var reopened = await _store.OpenAsync();
        ExpectState(reopened, state, "a master opened after the run");
        foreach (var (id, position) in positions)
        {
            var status = await reopened.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
            if (status.State != LatticeOperationStateEnum.Expired)
            {
                Assert.True(status.Result?.Position.Sequence == position, $"After a reopen the status of a write is {status.State}: {written[id]}. {Describe()}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        Confirm();
        await CloseAsync();
        _stop.Dispose();
    }

    // Beside a told group a write that waits can be refused at the end of a window although the standby is back, so the last
    // writes come when nothing waits any more and one more window has passed: a check that found the store silent may have been
    // pausing. From then on the clocks stand still, and nothing can end by its age, by a deadline or by the end of a window.
    private async Task ExpectTakenAsync()
    {
        var settled = Eventually.HoldsAsync(() => _master.GetLocalStatus() is { Reason: LatticeStatusReasonEnum.None, QueuedWrites: 0 },
            () => $"{_master.Counters.QueuedWrites} writes never left the master. {Describe()}");
        while (!settled.IsCompleted)
        {
            await StepAsync(settled, generations: false);
        }

        await settled;
        await PassAsync(WriteCoordinator.GenerationDuration);
        for (var moved = TimeSpan.Zero; moved < StoreWithStandby.Recovery; moved += StoreWithStandby.Step)
        {
            await StepAsync(generations: false);
        }

        // A child whose link was cut comes back in real time. Once it is connected and has the last generation, its writes
        // reach the master with an ID that is taken.
        var generation = await _master.Parts!.Coordinator.GenerationAsync(CancellationToken.None).AsTask().WaitAsync(Bound);
        await ExpectTakenAsync(_master);
        foreach (var child in new[] { _child, _returning })
        {
            await Eventually.HoldsAsync(
                () => child.Forwarder!.Generation >= generation && Returning.IsIn(child, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None),
                () => $"Of {NameOf(child)}: {Returning.Describe(child)}, generation {child.Forwarder!.Generation}, and the master has {generation}. {Describe()}");
            await ExpectTakenAsync(child);
        }
    }

    private async Task ExpectTakenAsync(EngineDatabase node)
    {
        var name = NameOf(node);
        var last = new RandomWrite(RandomWriteKindEnum.Upsert, (Keys + 1, Interlocked.Increment(ref _counts)));
        var write = CallAsync(node, last);
        await Eventually.HoldsAsync(() => write.IsCompleted, () => $"The store confirms and a write through {name} has no answer. {Describe()}");
        await write;
        Assert.True(last.Position is not null, $"The store confirms and a write through {name} did not succeed: {last}. {Describe()}");
    }

    private async Task OpenAsync()
    {
        _master = EngineDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Schema = PieceSchema.Schema,
            PersistenceProvider = _store.Provider,
            ListenUri = LoopbackAddresses.NextListenUri(),
            OpenTimeout = Bound,
            SlowPeerTimeout = ReplicationNodes.BeyondTheBound,
            OperationSubmitting = Submitting,
            PersistenceAttemptTimeout = _attempt,
            PersistenceRecoveryTimeout = StoreWithStandby.Recovery,
            LeadershipCheckInterval = StoreWithStandby.Step,
        }, new EngineTestInputs
        {
            OperationTime = _store.Time,
            LeadershipTime = _store.Leadership,
            BeforeStoreCall = () => Note("call"),
            DisableBackgroundMaintenance = true,
        });
        await ReplicationNodes.OpenListeningAsync(_master);
        await DurableMaster.WatchingAsync(_store.Time);
        await DurableMaster.WatchingAsync(_store.Leadership, waits: 1);
        _child = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(_master.ListenUri!, submitting: Submitting), new EngineTestInputs { Time = new StillTime() });
        _link = ReturningLink.Start(_master.ListenUri!);
        _returning = await Returning.OpenChildAsync(_link, Returning.ReturningByItself(), submitting: Submitting);
    }

    private async Task CloseAsync()
    {
        foreach (var node in new[] { _returning, _child })
        {
            if (node is not null)
            {
                await node.DisposeAsync().AsTask().WaitAsync(Bound);
            }
        }

        if (_link is not null)
        {
            await _link.DisposeAsync();
        }

        if (_master is not null)
        {
            await _master.DisposeAsync().AsTask().WaitAsync(Bound);
        }
    }

    // The callback runs in the flow of the call that made the write.
    private void Submitting(LatticeOperationId id)
    {
        if (_submitted.Value is { } write)
        {
            write.Id = id;
        }
    }

    private async Task StepAsync(Task? until = null, bool generations = true)
    {
        await Eventually.HoldsAsync(() => until is { IsCompleted: true } || _store.Leadership.ArmCount > _arms, () => $"The master armed no timer. {Describe()}");
        Assert.True(_master.State == LatticeDatabaseStateEnum.Ready, $"The master is {_master.State}. {Describe()}");
        _arms = _store.Leadership.ArmCount;
        _steps++;
        _store.Leadership.Advance(StoreWithStandby.Step);
        _store.Leadership.DeliverDueTimers();
        if (generations)
        {
            await PassAsync(_generationStep);
        }
    }

    // The clock of the attempts, by more than one of them. The store answers every call at once, so the clock moves as the one
    // that is out ends, also one that still waits for its thread: given up for that, a window of them would pass as one of silence.
    private async Task PassAsync(TimeSpan time)
    {
        var moved = _store.Time.AdvanceOnceEndedAsync(time, IsCall);
        await moved.WaitAsync(Bound).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Assert.True(moved.IsCompleted, $"A call to the store did not end. {Describe()}");
        _store.Time.DeliverDueTimers();
    }

    // Whether the timer is that of the attempt of a call: the call is its state.
    private static bool IsCall(object? state) => state is CommitCall or LeadershipCall or LookupCall or RemovalCall;

    private void Change()
    {
        // The store answers for some steps after each silence.
        var choice = _silent ? Next(75) : Next(100);
        _silent = false;
        var length = 1 + Next(35);
        switch (choice)
        {
            case < 25:
                length = 1 + Next(8);
                Confirm();
                break;

            case < 60:
                Lose(flickers: false);
                break;

            case < 75:
                Lose(flickers: true);
                break;

            case < 90:
                length = 1 + Next(Silence);
                _silent = true;
                Vanish();
                break;

            default:
                length = 1;
                _link.Cut();
                break;
        }

        if (!_silent)
        {
            length = Math.Max(length, _away ? Answering : 1);
        }

        _nextChange = _steps + length;
        _log.Enqueue($"{_steps}: {(choice < 25 ? "confirms" : choice < 60 ? "away" : choice < 75 ? "flickers" : choice < 90 ? "silent" : "cut")} for {length}");
    }

    private void Confirm()
    {
        lock (_changing)
        {
            _flickers = false;
            _away = false;
            _store.ReturnStandby();
        }
    }

    private void Lose(bool flickers)
    {
        lock (_changing)
        {
            _store.LoseStandby(reaches: Next(2) == 0);
            _away = true;
            _flickers = flickers;
        }
    }

    private void Vanish()
    {
        lock (_changing)
        {
            _flickers = false;
            _away = true;
            _store.BecomeUnreachable();
        }
    }

    private void Flicker(bool disconnects)
    {
        lock (_changing)
        {
            if (_flickers)
            {
                _store.LoseStandby(reaches: Next(2) == 0);
                if (disconnects)
                {
                    _store.Disconnect();
                }
            }
        }
    }

    private Task SaveAsync() => _away
        ? Task.FromException(new LatticeException(LatticeErrorEnum.IndeterminateOutcome, "The store did not confirm the save."))
        : Task.CompletedTask;

    private int Next(int below)
    {
        lock (_chaos)
        {
            return _chaos.Next(below);
        }
    }

    private async Task WriteAsync(EngineDatabase node, Random random)
    {
        // Only a node that keeps its connection holds a lock over a whole write.
        var locks = node != _returning;
        while (!_stop.IsCancellationRequested)
        {
            switch (random.Next(8))
            {
                case 0 or 1 when locks:
                    await IncrementAsync(node, random);
                    break;

                case 2 when _writes.ToArray() is { Length: > 0 } writes:
                    // Any node can ask about the ID of any write, or repeat one that is not guarded by a lock.
                    var other = writes[random.Next(Math.Max(0, writes.Length - 20), writes.Length)];
                    await AskAsync(node, other);
                    if (other.Kind != RandomWriteKindEnum.Increment && random.Next(3) == 0)
                    {
                        await RepeatAsync(node, other, random);
                        Read(node, other);
                    }

                    break;

                default:
                    var write = Choose(random);
                    await CallAsync(node, write);
                    while (write.Position is null && write.Id.IsValid && random.Next(3) == 0 && !_stop.IsCancellationRequested)
                    {
                        await RepeatAsync(node, write, random);
                    }

                    Read(node, write);
                    break;
            }

            await Task.Delay(1);
        }
    }

    private RandomWrite Choose(Random random)
    {
        var key = 1 + random.Next(Keys);
        var count = Interlocked.Increment(ref _counts);
        return random.Next(7) switch
        {
            0 or 1 => new RandomWrite(RandomWriteKindEnum.Insert, (key, count)),
            2 => new RandomWrite(RandomWriteKindEnum.Replace, (key, count)),
            3 => new RandomWrite(RandomWriteKindEnum.Delete, (key, null)),
            4 => new RandomWrite(RandomWriteKindEnum.Batch, (key, count), (1 + (key % Keys), random.Next(2) == 0 ? null : count)),
            _ => new RandomWrite(RandomWriteKindEnum.Upsert, (key, count)),
        };
    }

    // Reads and writes a counter under its lock. In the order of the store each increment then follows the one before it,
    // also when the holder left with a write whose outcome it does not know.
    private async Task IncrementAsync(EngineDatabase node, Random random)
    {
        var counter = random.Next(Counters);
        ILatticeLockHandle handle;
        try
        {
            handle = await node.Locks.AcquireExclusiveAsync($"counter {counter}");
        }
        catch (LatticeException)
        {
            return;
        }

        var key = FirstCounter + counter;
        var write = new RandomWrite(RandomWriteKindEnum.Increment, (key, (node.Set<PieceSchema.Piece>().Get(key)?.Count ?? 0) + 1));
        if (!handle.LockLostToken.IsCancellationRequested)
        {
            await CallAsync(node, write);
            while (write.Position is null && write.Id.IsValid && random.Next(2) == 0 && !_stop.IsCancellationRequested)
            {
                await RepeatAsync(node, write, random);
            }
        }

        await handle.DisposeAsync();
    }

    private async Task CallAsync(EngineDatabase node, RandomWrite write)
    {
        _submitted.Value = write;
        try
        {
            var result = await write.CallAsync(node, repeatOf: default, CancellationToken.None);
            write.Id = result.OperationId;
            write.Succeeded(NameOf(node), result);
        }
        catch (LatticeException failure)
        {
            Told(node, write, failure, repeats: false);
        }
        finally
        {
            _submitted.Value = null;
            _writes.Enqueue(write);
        }
    }

    // Some callers do not wait for the answer.
    private async Task RepeatAsync(EngineDatabase node, RandomWrite write, Random random)
    {
        if (!write.Id.IsValid)
        {
            return;
        }

        write.Repeats();
        using var leaves = new CancellationTokenSource(random.Next(3) == 0 ? TimeSpan.FromMilliseconds(random.Next(1, 20)) : Timeout.InfiniteTimeSpan);
        try
        {
            write.Succeeded(NameOf(node), await write.CallAsync(node, write.Id, leaves.Token));
        }
        catch (OperationCanceledException)
        {
            write.Failed(NameOf(node), "cancelled", mayHaveRun: true, groups: null);
        }
        catch (LatticeException failure)
        {
            Told(node, write, failure, repeats: true);
        }
    }

    // A child that lost its master tells its caller itself, while the write can still wait at the master to be sent. An ID that
    // is over says of a new write that it never ran, and nothing of an earlier call.
    private void Told(EngineDatabase node, RandomWrite write, LatticeException failure, bool repeats)
    {
        var mayHaveRun = failure.Error is LatticeErrorEnum.IndeterminateOutcome or LatticeErrorEnum.SynchronizationTimeout
            || (repeats && failure.Error == LatticeErrorEnum.OperationExpired);
        var cause = failure.InnerException is { } inner ? $" from {inner.GetType().Name} '{inner.Message}'" : "";
        write.Failed(NameOf(node), $"{failure.Error} '{failure.Message}'{cause}", mayHaveRun, node == _returning ? null : _store.Provider.Commits.Count);
    }

    private async Task AskAsync(EngineDatabase node, RandomWrite write)
    {
        if (!write.Id.IsValid)
        {
            return;
        }

        try
        {
            var status = await node.GetOperationStatusAsync(write.Id);
            _statuses.Enqueue((write, status.State, status.Result?.Position.Sequence));
        }
        catch (LatticeException)
        {
            // A child without its master cannot ask.
        }
    }

    // What the node shows of the keys of a write once its call has ended, and the position it owed before the read: a caller
    // that is told later says nothing of what the read had to show.
    private void Read(EngineDatabase node, RandomWrite write)
    {
        foreach (var (key, _) in write.Effects)
        {
            var told = PositionOwed(node, write);
            PieceSchema.Piece? piece;
            try
            {
                piece = node.Set<PieceSchema.Piece>().Get(key);
            }
            catch (LatticeException)
            {
                return;
            }

            Assert.True(piece is null || RandomWrite.IsWhole(piece), $"A node shows a piece {key} with the content of another write. {Describe()}");
            _reads.Enqueue((NameOf(node), write, key, piece?.Count, told));
        }
    }

    // The master publishes a write before it tells anybody, on any node. A child applies one before it tells its own callers,
    // and may still lag behind what the callers of another node were told.
    private ulong? PositionOwed(EngineDatabase node, RandomWrite write) => node == _master ? write.Position : write.PositionToldOn(NameOf(node));

    private string NameOf(EngineDatabase node) => node == _master ? "the master" : node == _child ? "the child" : "the child whose link breaks";

    private async Task CheckpointAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _master.CheckpointAsync(_stop.Token);
                await Task.Delay(5, _stop.Token);
            }
            catch (Exception failure) when (failure is OperationCanceledException or LatticeException)
            {
                await Task.Yield();
            }
        }
    }

    private void ExpectTold(RandomWrite write, Dictionary<LatticeOperationId, ulong> positions)
    {
        ulong? stored = positions.TryGetValue(write.Id, out var position) ? position : null;
        if (write.Position is not null)
        {
            Assert.True(write.Position == stored, $"The store has {stored?.ToString() ?? "nothing"} of a write that was reported: {write}. {Describe()}");
        }

        if (write.NeverRan)
        {
            Assert.True(stored is null, $"A write whose callers were told that nothing ran is in the store at {stored}: {write}. {Describe()}");
        }

        if (write.GroupsWhenTold is { } groups)
        {
            var last = _store.Provider.Commits.FindLastIndex(ids => ids.Contains(write.Id));
            Assert.True(last < groups, $"A write was sent again after its caller had been told: {write}. {Describe()}");
        }
    }

    private void ExpectStatuses(Dictionary<LatticeOperationId, ulong> positions)
    {
        foreach (var (write, state, position) in _statuses)
        {
            var stored = positions.TryGetValue(write.Id, out var found);
            if (state == LatticeOperationStateEnum.Committed)
            {
                Assert.True(stored && position == found, $"A status said Committed at {position}, and the store has {found}: {write}. {Describe()}");
            }
            else if (state == LatticeOperationStateEnum.Rejected)
            {
                Assert.False(stored, $"A status said Rejected for a write that is in the store: {write}. {Describe()}");
            }
        }
    }

    // A node shows only what the store holds, and nothing older than a write whose position it owed (PositionOwed).
    private void ExpectReads(Dictionary<ulong, RandomWrite> journal)
    {
        var byKey = journal.SelectMany(entry => entry.Value.Effects.Select(effect => (effect.Key, effect.Count, Sequence: entry.Key)))
            .GroupBy(effect => effect.Key).ToDictionary(group => group.Key, group => group.ToList());
        foreach (var (node, write, key, count, told) in _reads)
        {
            if (count is null && told is null)
            {
                continue;
            }

            var changes = byKey.GetValueOrDefault(key, []);
            var oldest = told is { } position ? LastBefore(changes, position) : 0;
            if (changes.Any(change => change.Count == count && change.Sequence >= oldest))
            {
                continue;
            }

            var held = string.Join(", ", changes.Select(change => $"{change.Count?.ToString() ?? "none"} at {change.Sequence}"));
            Assert.Fail($"Piece {key} had the count {count?.ToString() ?? "none"} on {node}, which owed {(told is null ? "no position" : $"position {told}")} before the read. The store has: {held}. The write read: {write}. {Describe()}");
        }
    }

    // The last change of the key up to the position, which a read after the position shows or a later one.
    private static ulong LastBefore(List<(long Key, int? Count, ulong Sequence)> changes, ulong position) =>
        changes.Where(change => change.Sequence <= position).Max(change => change.Sequence);

    // The state that the writes leave in the order of the store. Each condition held when its write ran.
    private Dictionary<long, int> Replay(IEnumerable<RandomWrite> writes)
    {
        var state = new Dictionary<long, int>();
        foreach (var write in writes)
        {
            var (first, value) = write.Effects[0];
            var holds = write.Kind switch
            {
                RandomWriteKindEnum.Insert => !state.ContainsKey(first),
                RandomWriteKindEnum.Replace => state.ContainsKey(first),
                RandomWriteKindEnum.Increment => value == state.GetValueOrDefault(first) + 1,
                _ => true,
            };
            Assert.True(holds, $"In the order of the store a write follows a state it cannot follow, {first} at {state.GetValueOrDefault(first)}: {write}. {Describe()}");
            foreach (var (key, count) in write.Effects)
            {
                if (count is { } given)
                {
                    state[key] = given;
                }
                else
                {
                    state.Remove(key);
                }
            }
        }

        return state;
    }

    private void ExpectState(EngineDatabase node, Dictionary<long, int> state, string name)
    {
        var pieces = node.Set<PieceSchema.Piece>().Enumerate().ToList();
        Assert.All(pieces, piece => Assert.True(RandomWrite.IsWhole(piece), $"The piece {piece.Id} of {name} has the content of another write. {Describe()}"));
        var held = string.Join(", ", pieces.OrderBy(piece => piece.Id).Select(piece => $"{piece.Id}={piece.Count}"));
        Assert.True(string.Join(", ", state.OrderBy(piece => piece.Key).Select(piece => $"{piece.Key}={piece.Value}")) == held, $"What {name} holds is not what the store leaves: {held}. {Describe()}");
    }

    private async Task ExpectLocksFreeAsync(IEnumerable<EngineDatabase> nodes)
    {
        foreach (var node in nodes.Distinct())
        {
            for (var counter = 0; counter < Counters; counter++)
            {
                var name = $"counter {counter}";
                await using var free = await node.Locks.TryAcquireExclusiveAsync(name).AsTask().WaitAsync(Bound);
                Assert.True(free is not null, $"The lock {name} is still held although everybody has left. {Describe()}");
            }
        }
    }

    private void Note(string what)
    {
        _calls.Enqueue($"{_steps} {what}");
        if (_calls.Count > LastNotes)
        {
            _calls.TryDequeue(out _);
        }
    }

    private string Describe() =>
        $"Seed {_seed}, step {_steps}, {_writes.Count} writes, {_store.Answers} answers; the store {string.Join(", ", _log.TakeLast(12))}; its last calls: {string.Join(", ", _calls)}; the master is {_master.State} with {_master.GetLocalStatus().Reason}.";
}
