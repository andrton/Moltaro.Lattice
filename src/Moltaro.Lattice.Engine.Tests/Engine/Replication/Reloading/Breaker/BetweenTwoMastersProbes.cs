using System.Collections.Concurrent;
using System.Diagnostics;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "nothing of one history is taken for the same of another": a child whose address leads now to one and now to
// the other of two masters, each with a history of its own and both writing, while its application reads, writes, repeats,
// asks for outcomes, waits for positions and takes locks. The entries of the first master are of even rounds and those of the
// second of odd ones. The seed gives the changes of the master; the threads decide what they meet.
public sealed class BetweenTwoMastersProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = LongRun.Number("LATTICE_BREAKER_RUNS", 1);

    private static readonly int Seconds = LongRun.Number("LATTICE_BREAKER_SECONDS", 2);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    private const int SmallData = 32;

    // So often is one question asked at the end, when no new connection fails: more refusals than a few are a defect.
    private const int Attempts = 5;

    private readonly EngineDatabase[] _masters = new EngineDatabase[2];

    private readonly ConcurrentQueue<Told> _told = [];

    // The latest round that a read of either master has found.
    private readonly long[] _seen = [0, 1];

    // The histories the child has served, in their order, each from the moment it was there to be read.
    private readonly List<(ulong History, long From)> _served = [];

    private EngineDatabase _child = null!;

    private long _notes = 1_000;

    private int _waits;

    private int _reads;

    private int _locks;

    // The questions at the end that were asked again.
    private int _refusals;

    // The writes that ran, and that the child could not confirm.
    private readonly ConcurrentQueue<long> _unconfirmed = [];

    private volatile bool _running = true;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task What_a_child_between_two_masters_reads_writes_and_is_told_belongs_to_the_one_it_says(int seed)
    {
        for (var master = 0; master < 2; master++)
        {
            _masters[master] = await ReplicationNodes.OpenMasterAsync(ReplicationNodes.MasterOptions(ReloadSchema.Schema, LoopbackAddresses.NextListenUri()), new EngineTestInputs());
            await ReloadSchema.WriteRoundAsync(_masters[master], 2 + master, SmallData);
        }

        await using var first = _masters[0];
        await using var second = _masters[1];
        var memory = new CountingNativeAllocator();
        await using var link = FailingLink.Start(first.ListenUri!, seed, TimeSpan.FromMilliseconds(100), damages: true);
        var options = Returning.ChildOptions(link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(4), reloadRead: TimeSpan.FromDays(1));
        _child = EngineDatabase.Create(options, new EngineTestInputs { Allocator = memory, AtReloadStep = Reached });
        await using var child = _child;
        await child.OpenAsync().AsTask().WaitAsync(Bound);
        Served();

        var calls = new List<Task>
        {
            Task.Run(() => LeadAsync(link, new Random(seed))), Task.Run(() => WriteRoundsAsync(0)), Task.Run(() => WriteRoundsAsync(1)), OwnThread.Run(Watch),
        };
        calls.AddRange(Enumerable.Range(0, 3).Select(number => Task.Run(() => WriteAsync(new Random(HashCode.Combine(seed, number, 1))))));
        calls.AddRange(Enumerable.Range(0, 2).Select(number => Task.Run(() => AskAsync(new Random(HashCode.Combine(seed, number, 2))))));
        calls.AddRange(Enumerable.Range(0, 3).Select(number => OwnThread.Run(() => Read(new Random(HashCode.Combine(seed, number, 3))))));
        calls.Add(Task.Run(LockAsync));
        try
        {
            await Task.WhenAny([.. calls, Task.Delay(TimeSpan.FromSeconds(Seconds))]);
            _running = false;
            link.Mend();
            await BoundedWait.ForAsync(Task.WhenAll(calls), "The calls on the child", 2 * Bound);
            await ExpectAsync(link);
        }
        finally
        {
            _running = false;
            output.WriteLine($"seed {seed}: {link.Connections} connections, {_served.Count - 1} reloads; {_told.Count(told => told.Position is not null)} writes ran, {_unconfirmed.Count} of them unconfirmed, {_told.Count(told => told.IsUnknown)} are unknown and {_told.Count} in all; {_waits} waits succeeded, {_locks} locks were held, {_reads} reads, {_refusals} refusals at the end.");
        }

        await child.CloseAsync().AsTask().WaitAsync(Bound);
        memory.ExpectEverythingReturned();
        Assert.True(_served.Select(served => served.History).Distinct().Count() == 2, "The child was never with the other master.");
    }

    // At the end: each master, and the child with either of them, holds the writes of its history and no other one.
    private async Task ExpectAsync(FailingLink link)
    {
        for (var at = 0; at < 2; at++)
        {
            var master = _masters[at];
            link.LeadTo(master.ListenUri!);
            link.Fail();
            link.Mend();
            var notes = await ReloadSchema.ExpectSameNotesAsync(master, _child, () => FollowsAsync(master), Describe);
            foreach (var told in _told)
            {
                var isThere = notes.Contains(told.Note);
                Assert.True(told.IsUnknown || isThere == (told.Position?.History == master.Position.History),
                    $"The write {told.Note} is {(isThere ? "" : "not ")}there on the master {at}, and its caller was told {told.Position?.ToString() ?? "that it did not run"}.");
                if (told.Position is { } position && position.History == master.Position.History)
                {
                    ExpectStatus(told, await AskAsync(link, told.Id!.Value), mayBeUnknown: false);
                }
            }

            await ExpectFreeAsync(link);
        }

        var both = (await ReloadSchema.NotesOfAsync(_masters[0])).Intersect(await ReloadSchema.NotesOfAsync(_masters[1])).ToList();
        Assert.True(both.Count == 0, $"The writes {string.Join(", ", both)} ran on both masters.");
    }

    // The child is where the master is. That can still move: a write whose caller was left without an answer may run now.
    private Task FollowsAsync(EngineDatabase master) => Eventually.HoldsAsync(() => Returning.FollowsAt(_child, master.Position),
        () => $"The child does not follow its master at {master.Position}: {Describe()}.");

    private string Describe() => $"{Returning.Describe(_child)}, at {_child.GetLocalStatus().Position?.ToString() ?? "no position"}";

    // The outcome from the master the child is with.
    private async Task<LatticeOperationStatus> AskAsync(FailingLink link, LatticeOperationId id)
    {
        LatticeOperationStatus status = null!;
        await AnsweredAsync(link, async () =>
        {
            status = await _child.GetOperationStatusAsync(id).AsTask().WaitAsync(Bound);
            return status.State == LatticeOperationStateEnum.Unknown ? $"The outcome of {id} is unknown" : null;
        });
        return status;
    }

    // The child gets the lock from the master it is with.
    private Task ExpectFreeAsync(FailingLink link) => AnsweredAsync(link, async () =>
    {
        try
        {
            await using var free = await _child.Locks.AcquireExclusiveAsync("one", CancellationToken.None).AsTask().WaitAsync(Bound);
            return null;
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
        {
            return $"The child was refused the lock ({exception.Message})";
        }
    });

    // Asks the child while it follows its master, until the question gives no refusal. A child is left without an answer
    // only when its connection has ended, and it then makes another one, over which it is asked again.
    private async Task AnsweredAsync(FailingLink link, Func<Task<string?>> ask)
    {
        string? refusal = null;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            // Read before the child is seen to follow: once that connection has ended there is another one.
            var connections = link.Connections;
            await Eventually.HoldsAsync(() => Returning.IsIn(_child, LatticeConnectionStateEnum.Connected, LatticeStatusReasonEnum.None),
                () => $"The child does not follow its master again: {Returning.Describe(_child)}.");
            refusal = await ask();
            if (refusal is null)
            {
                return;
            }

            _refusals++;
            await Eventually.HoldsAsync(() => link.Connections > connections,
                () => $"{refusal}, and no connection has ended: {Returning.Describe(_child)}.");
        }

        Assert.Fail($"{refusal}, {Attempts} times in a row, and each time the connection had ended.");
    }

    // The address leads to either master, and the connection the child has fails. The next ones may as well.
    private async Task LeadAsync(FailingLink link, Random random)
    {
        while (_running)
        {
            link.LeadTo(_masters[random.Next(2)].ListenUri!);
            link.Fail();
            await Task.Delay(random.Next(1, 20));
            link.Mend();
            await Task.Delay(random.Next(1, 60));
        }
    }

    private async Task WriteRoundsAsync(int master)
    {
        for (long round = 4 + master; _running; round += 2)
        {
            await ReloadSchema.WriteRoundAsync(_masters[master], round, SmallData);
            await Task.Delay(5);
        }
    }

    // A write whose outcome is unknown is repeated under its ID for as long as the calls go on.
    private async Task WriteAsync(Random random)
    {
        while (_running)
        {
            var note = new ReloadSchema.Note { Id = Interlocked.Increment(ref _notes), Text = "note" };
            LatticeOperationId? id = null;
            LatticePosition? position = null;
            do
            {
                try
                {
                    var set = _child.Set<ReloadSchema.Note>();
                    var result = await (id is { } repeat ? set.InsertAsync(note, repeat) : set.InsertAsync(note)).AsTask().WaitAsync(2 * Bound);
                    Assert.True(id is null || id == result.OperationId, $"A repeat of {id} was answered for {result.OperationId}.");
                    (id, position) = (result.OperationId, result.Position);
                    break;
                }
                catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.IndeterminateOutcome)
                {
                    id ??= exception.OperationId;
                }
                catch (LatticeException exception) when (exception.CommittedPosition is { } committed)
                {
                    // It ran, and the child went to the other master before it had applied it.
                    Assert.True(id is null || id == exception.OperationId, $"A repeat of {id} was answered for {exception.OperationId}.");
                    (id, position) = (exception.OperationId, committed);
                    _unconfirmed.Enqueue(note.Id);
                    break;
                }
                catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable || exception.Error == LatticeErrorEnum.HistoryMismatch)
                {
                    // A first attempt did not run, and a repeat says nothing about the one before.
                }

                await Task.Delay(random.Next(1, 5));
            }
            while (_running && id is not null);

            _told.Enqueue(new Told(note.Id, id, position));
        }
    }

    // What became of a write, and whether its change is here.
    private async Task AskAsync(Random random)
    {
        while (_running)
        {
            await Task.Delay(1);
            if (_told.ToArray() is not { Length: > 0 } all || all[random.Next(Math.Max(0, all.Length - 20), all.Length)] is not { Position: { } position } told)
            {
                continue;
            }

            var from = Stopwatch.GetTimestamp();
            try
            {
                if (random.Next(2) == 0)
                {
                    ExpectStatus(told, await _child.GetOperationStatusAsync(told.Id!.Value).AsTask().WaitAsync(2 * Bound), mayBeUnknown: true);
                    continue;
                }

                await _child.WaitForPositionAsync(position, TimeSpan.FromMilliseconds(random.Next(1, 50))).AsTask().WaitAsync(Bound);
                Interlocked.Increment(ref _waits);
            }
            catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.HistoryMismatch or LatticeErrorEnum.SynchronizationTimeout)
            {
                continue;
            }

            lock (_served)
            {
                var began = _served.FindLastIndex(served => served.From <= from);
                Assert.True(_served.Skip(Math.Max(0, began)).Any(served => served.History == position.History),
                    $"A wait for {position} succeeded on a child that had {string.Join(", ", _served.TakeLast(4).Select(served => $"{served.History:x} from {served.From}"))} and was asked at {from}.");
            }
        }
    }

    private static void ExpectStatus(Told told, LatticeOperationStatus status, bool mayBeUnknown)
    {
        if (!mayBeUnknown || status.State != LatticeOperationStateEnum.Unknown)
        {
            Assert.Equal((LatticeOperationStateEnum.Committed, told.Position), (status.State, status.Result?.Position));
        }
    }

    // Each read finds one load, and none that is older than what a read of the same master had found before it began.
    private void Read(Random random)
    {
        var reads = new EntryReads(_child);
        while (_running)
        {
            var kind = EntryReads.Kinds.ElementAt(random.Next(EntryReads.Kinds.Count()));
            long[] before = [Volatile.Read(ref _seen[0]), Volatile.Read(ref _seen[1])];
            long[] found;
            try
            {
                found = reads.Read(kind);
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable && !EntryReads.SingleKinds.Contains(kind))
            {
                continue;
            }

            Interlocked.Increment(ref _reads);
            if (EntryReads.IsByArea(kind))
            {
                // The round is a part of its key, so a step can miss an entry that a write moves.
                if (found.Length == 0)
                {
                    continue;
                }
            }
            else
            {
                Assert.Equal(EntryReads.CountOf(kind), found.Length);
            }

            var master = found[0] % 2;
            Assert.True(found.All(round => round % 2 == master), $"The read '{kind}' found entries of both masters: {string.Join(' ', found.Distinct())}.");
            Assert.True(found.Min() >= before[master], $"The read '{kind}' found the round {found.Min()}, after a read had found {before[master]}.");
            for (var latest = before[master]; latest < found.Min();)
            {
                var other = Interlocked.CompareExchange(ref _seen[master], found.Min(), latest);
                latest = other == latest ? found.Min() : other;
            }
        }
    }

    // A lock is that of the master of its moment, and is lost with it.
    private async Task LockAsync()
    {
        while (_running)
        {
            try
            {
                await using var handle = await _child.Locks.TryAcquireExclusiveAsync("one", TimeSpan.FromMilliseconds(20)).AsTask().WaitAsync(Bound);
                if (handle is not null)
                {
                    Interlocked.Increment(ref _locks);
                    await Task.Delay(1);
                }
            }
            catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome)
            {
                await Task.Delay(1);
            }
        }
    }

    // The status names the history of one of the masters, and goes forward in each.
    private void Watch()
    {
        var last = new Dictionary<ulong, ulong> { [_masters[0].Position.History] = 0, [_masters[1].Position.History] = 0 };
        while (_running)
        {
            if (_child.GetLocalStatus().Position is { } position)
            {
                var sequence = PositionSequence.Of(position);
                Assert.True(last.TryGetValue(position.History, out var before), $"The child is at {position}, which neither master has.");
                Assert.True(sequence >= before, $"The child was at {before} and then at {position}.");
                last[position.History] = sequence;
            }

            Thread.Sleep(1);
        }
    }

    private void Reached(ReloadStepEnum step)
    {
        if (step == ReloadStepEnum.Published)
        {
            Served();
        }
    }

    // From just before the child is Ready with it.
    private void Served()
    {
        lock (_served)
        {
            _served.Add((_child.Clock!.History, Stopwatch.GetTimestamp()));
        }
    }

    // What the caller of a write knows in the end: the position at which it ran, that it did not run, or neither.
    private sealed record Told(long Note, LatticeOperationId? Id, LatticePosition? Position)
    {
        public bool IsUnknown => Id is not null && Position is null;
    }
}
