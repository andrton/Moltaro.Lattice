using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.Concurrency;
using Moltaro.Lattice.TestSupport.Options;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Positions;
using Xunit;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.TestSupport.Replication;

// A master and children that lose it again and again at any byte, while every node writes. Each write appends its own
// number to an item, so that the lists of the items say which writes ran, in which order and how often. A store makes the
// master durable; at the end it is opened again and asked for every operation. The bytes that the master keeps for a lost
// child, few enough, make nearly every loss end in a load.
internal sealed class WritesOverLosses(int seed, ILatticePersistenceProvider? store = null, long? keptForAChild = null) : IAsyncDisposable
{
    private const int Children = 3;

    private const int WritersOfAChild = 3;

    private const int Items = 9;

    private readonly List<FailingLink> _links = [];

    private readonly List<ILatticeDatabase> _children = [];

    private readonly ConcurrentDictionary<int, Executed> _executed = [];

    private readonly ConcurrentBag<int> _refused = [];

    // The operations of every write that ran, deletes and inserts among them, and of those that did not, as their callers know them.
    private readonly ConcurrentDictionary<LatticeOperationId, LatticePosition> _ran = [];

    private readonly ConcurrentBag<LatticeOperationId> _didNotRun = [];

    private ILatticeDatabase _master = null!;

    private int _numbers;

    private int _unknown;

    private int _waits;

    private volatile bool _writing = true;

    private bool _agreed;

    public string Describe() =>
        $"seed {seed}: {_links.Sum(link => link.Connections)} connections, {_executed.Count} writes ran, {_refused.Count} did not, {_unknown} times an outcome was unknown, {_waits} waits on another node";

    public int Unknown => _unknown;

    public IReadOnlyList<ILatticeDatabase> Nodes => _children;

    // Opens the child of the number given instead of LatticeDatabase.Create, for a test that gives it more than options.
    public Func<int, LatticeDatabaseOptions, ILatticeDatabase>? CreateChild { get; init; }

    // Whether a connection that fails can also bring its side one wrong byte.
    public bool Damages { get; init; }

    // How long the master waits for a child that confirms nothing.
    public TimeSpan SlowPeerTimeout { get; init; } = new LatticeDatabaseOptions().SlowPeerTimeout;

    public static IReadOnlyList<string> Keys => [.. Enumerable.Range(0, Items).Select(KeyOf)];

    // A durable master where a store is given.
    public async Task StartAsync()
    {
        _master = await OpenMasterAsync();
        for (var item = 0; item < Items; item++)
        {
            var added = UpdateSchema.Item(KeyOf(item));
            added.Scores = [];
            await _master.Set<UpdateItem>().InsertAsync(added);
        }

        for (var child = 0; child < Children; child++)
        {
            var link = FailingLink.Start(_master.ListenUri!, unchecked((seed * 397) + child), damages: Damages);
            _links.Add(link);
            var options = new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                Role = LatticeRoleEnum.Child,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                MasterUri = link.Address,
                OpenTimeout = Bound,
                SlowPeerTimeout = TimeSpan.FromHours(1),
                SynchronizationTimeout = Bound,
                ShortestReconnectPause = TimeSpan.FromMilliseconds(1),
                LongestReconnectPause = TimeSpan.FromMilliseconds(8),
                ReloadReadTimeout = TimeSpan.FromHours(1),
            };
            _children.Add(await OpenAsync(CreateChild?.Invoke(child, options) ?? LatticeDatabase.Create(options)));
        }
    }

    // Writes on every node for the time given, while the links fail, and then until each write has an outcome.
    public Task RunAsync(TimeSpan time) => RunAsync(Task.Delay(time));

    // The same until the task given ends. What it fails with is thrown once the writes have ended.
    public async Task RunAsync(Task enough)
    {
        var writers = new List<Task> { Task.Run(() => WriteAsync(_master, new Random(seed))) };
        for (var child = 0; child < Children; child++)
        {
            for (var writer = 0; writer < WritersOfAChild; writer++)
            {
                var node = _children[child];
                var random = new Random(HashCode.Combine(seed, child, writer));
                writers.Add(Task.Run(() => WriteAsync(node, random)));
            }
        }

        _links.ForEach(link => link.Fail());
        await Task.WhenAny(Task.WhenAll(writers), enough);
        _writing = false;
        _links.ForEach(link => link.Mend());
        var ending = Task.WhenAll(writers);
        await Task.WhenAny(ending, Task.Delay(2 * Bound));
        Assert.True(ending.IsCompleted, $"The writes over the losses did not end. {Describe()}");
        await ending;
        await enough;
    }

    // Every node holds every write that ran once, in the order of the positions, and none that was refused; so does the store.
    public async Task ExpectAsync()
    {
        await WriteLastAsync();
        foreach (var child in _children)
        {
            // It can load the database again until now, and has no position meanwhile.
            await Eventually.HoldsAsync(() => child.GetLocalStatus() is { Connection: LatticeConnectionStateEnum.Connected, Reason: LatticeStatusReasonEnum.None } status && status.Position == _master.Position,
                () => $"A child is {child.GetLocalStatus().Connection} for {child.GetLocalStatus().Reason} at {child.GetLocalStatus().Position}, and its master at {_master.Position}. {Describe()}");
        }

        var refused = _refused.ToHashSet();
        for (var item = 0; item < Items; item++)
        {
            var expected = _executed.Where(write => write.Value.Items.Contains(item)).OrderBy(write => PositionSequence.Of(write.Value.Position)).Select(write => write.Key).ToArray();
            var actual = _master.Set<UpdateItem>().Get(KeyOf(item))!.Scores!;
            Assert.True(expected.SequenceEqual(actual), $"Item {item}. {Describe()}. Ran twice: [{string.Join(' ', actual.GroupBy(number => number).Where(group => group.Count() > 1).Select(group => group.Key))}], refused and ran: [{string.Join(' ', actual.Where(refused.Contains))}], lost: [{string.Join(' ', expected.Except(actual))}].");
        }

        // Every write that ran has a position of its own, and no other write ran.
        Assert.True((ulong)(Items + _ran.Count) == PositionSequence.Of(_master.Position), $"{Items + _ran.Count} writes ran as their callers know, and {PositionSequence.Of(_master.Position)} on the master. {Describe()}");
        Assert.Equal(_ran.Count, _ran.Values.Distinct().Count());
        Assert.Equal(Items, _master.Set<UpdateItem>().Enumerate().Count());

        var held = ContentsOf(_master);
        foreach (var child in _children)
        {
            Assert.Equal(held, ContentsOf(child));
        }

        if (store is not null)
        {
            await _master.DisposeAsync();
            _master = await OpenMasterAsync();
            Assert.Equal(held, ContentsOf(_master));
            await ExpectOutcomesAsync();
        }

        _agreed = true;
    }

    // A master whose session ended after the writes takes its store back for this one.
    private async Task WriteLastAsync()
    {
        using var bound = new CancellationTokenSource(2 * Bound);
        LatticeWriteResult? done = null;
        while (done is null)
        {
            Assert.False(bound.IsCancellationRequested, $"No write ran on the master after the losses. {Describe()}");
            var number = Interlocked.Increment(ref _numbers);
            done = await SubmitAsync(repeat => AppendAsync(_master, number, [0], repeat, CancellationToken.None));
            if (done is { } ran)
            {
                Assert.True(_executed.TryAdd(number, new Executed(ran.Position, [0])));
            }
        }
    }

    // The store knows each operation as its caller does.
    private async Task ExpectOutcomesAsync()
    {
        foreach (var (id, position) in _ran)
        {
            var status = await _master.GetOperationStatusAsync(id);
            Assert.True(status.State == LatticeOperationStateEnum.Committed && status.Result?.Position == position,
                $"The write {id} ran at {position}, and the store says {status.State} at {status.Result?.Position}. {Describe()}");
        }

        foreach (var id in _didNotRun)
        {
            var status = await _master.GetOperationStatusAsync(id);
            Assert.True(status.State == LatticeOperationStateEnum.Unknown, $"The write {id} did not run, and the store says {status.State}. {Describe()}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writing = false;
        foreach (var child in _children)
        {
            await EndAsync(child.DisposeAsync().AsTask());
        }

        foreach (var link in _links)
        {
            await EndAsync(link.DisposeAsync().AsTask());
        }

        if (_master is not null)
        {
            await EndAsync(_master.DisposeAsync().AsTask());
        }
    }

    // After a failure of the test a close may fail as well, as that of a master whose session has ended, and would hide it.
    private Task EndAsync(Task closing) =>
        _agreed ? closing : closing.ContinueWith(_ => { }, TaskScheduler.Default);

    private async Task WriteAsync(ILatticeDatabase node, Random random)
    {
        while (_writing)
        {
            var number = Interlocked.Increment(ref _numbers);
            var first = random.Next(Items);
            int[] items = random.Next(5) == 0 ? [first, (first + 1 + random.Next(Items - 1)) % Items] : [first];
            using var token = new CancellationTokenSource();
            if (random.Next(6) == 0)
            {
                token.CancelAfter(TimeSpan.FromMicroseconds(random.Next(1, 3_000)));
            }

            var result = await SubmitAsync(repeat => AppendAsync(node, number, items, repeat, token.Token));
            if (result is not { } done)
            {
                _refused.Add(number);
                await Task.Delay(1);
                continue;
            }

            Assert.True(_executed.TryAdd(number, new Executed(done.Position, items)));
            ExpectHeld(node, number, items, "the node that wrote it");
            if (random.Next(4) == 0)
            {
                var other = _children[random.Next(Children)];
                await other.WaitForPositionAsync(done.Position, Bound);
                Interlocked.Increment(ref _waits);
                ExpectHeld(other, number, items, "a node that waited for it");
            }

            if (random.Next(8) == 0)
            {
                await InsertAndDeleteAsync(node, number);
            }
        }
    }

    // An item of its own, so that places are freed and taken again.
    private async Task InsertAndDeleteAsync(ILatticeDatabase node, int number)
    {
        var item = UpdateSchema.Item($"own {number}");
        item.Data = new byte[number % 5_000];
        if (await SubmitAsync(repeat => repeat is { } id ? node.Set<UpdateItem>().InsertAsync(item, id) : node.Set<UpdateItem>().InsertAsync(item)) is null)
        {
            return;
        }

        LatticeWriteResult? deleted = null;
        while (deleted is null)
        {
            deleted = await SubmitAsync(repeat => repeat is { } id ? node.Set<UpdateItem>().DeleteAsync(item.Id, id) : node.Set<UpdateItem>().DeleteAsync(item.Id));
            await Task.Delay(1);
        }

        Assert.True(deleted.Value.Changed, $"The item {item.Id} was gone before its delete. {Describe()}");
    }

    // The result of the write once it ran, and null when the engine said that it did not. A write whose outcome is unknown
    // is submitted again under its own number until it is known.
    private async Task<LatticeWriteResult?> SubmitAsync(Func<LatticeOperationId?, ValueTask<LatticeWriteResult>> submit)
    {
        LatticeOperationId? repeat = null;
        while (true)
        {
            try
            {
                var result = await submit(repeat).AsTask().WaitAsync(2 * Bound);
                Assert.True(_ran.TryAdd(result.OperationId, result.Position), $"The operation {result.OperationId} was given to two writes. {Describe()}");
                Assert.True(repeat is null || repeat == result.OperationId, $"A repeat of {repeat} was answered for {result.OperationId}. {Describe()}");
                return result;
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.IndeterminateOutcome)
            {
                Interlocked.Increment(ref _unknown);
                repeat ??= exception.OperationId;
            }
            catch (Exception exception) when (exception is OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable })
            {
                if (repeat is null)
                {
                    if (exception is LatticeException { OperationId: { } id })
                    {
                        _didNotRun.Add(id);
                    }

                    return null;
                }
            }

            await Task.Delay(1);
        }
    }

    private static ValueTask<LatticeWriteResult> AppendAsync(ILatticeDatabase node, int number, int[] items, LatticeOperationId? repeat, CancellationToken token)
    {
        // A repeat waits as long as it takes.
        token = repeat is null ? token : CancellationToken.None;
        if (items.Length == 1)
        {
            var update = UpdateOf(node, number, items[0]);
            return repeat is { } id ? update.CommitAsync(id, token) : update.CommitAsync(token);
        }

        return CommitAsync();

        async ValueTask<LatticeWriteResult> CommitAsync()
        {
            using var batch = node.CreateWriteBatch();
            foreach (var item in items)
            {
                batch.Update(UpdateOf(node, number, item));
            }

            return await (repeat is { } id ? batch.CommitAsync(id, token) : batch.CommitAsync(token));
        }
    }

    private static LatticeUpdate UpdateOf(ILatticeDatabase node, int number, int item)
    {
        var update = node.Set<UpdateItem>().CreateUpdate(KeyOf(item));
        update.ListAppend("Scores", number);
        update.Assign("Login", $"{item} {number}");
        update.Assign("Home.City", $"city {number % 7}");
        return update;
    }

    private void ExpectHeld(ILatticeDatabase node, int number, int[] items, string which)
    {
        foreach (var item in items)
        {
            Assert.True(node.Set<UpdateItem>().Get(KeyOf(item))!.Scores!.Contains(number), $"Item {item} on {which} does not hold the write {number}. {Describe()}");
        }
    }

    private Task<ILatticeDatabase> OpenMasterAsync() => OpenAsync(LatticeDatabase.Create(new LatticeDatabaseOptions
    {
        DatabaseName = TestOptions.DatabaseName,
        PersistenceMode = store is null ? LatticePersistenceModeEnum.MemoryOnly : LatticePersistenceModeEnum.Durable,
        PersistenceProvider = store,
        Schema = UpdateSchema.Schema,
        ListenUri = LoopbackAddresses.NextListenUri(),
        PendingDeliveryByteLimit = keptForAChild,
        SlowPeerTimeout = SlowPeerTimeout,
    }));

    private static async Task<ILatticeDatabase> OpenAsync(ILatticeDatabase node)
    {
        await ListenFailure.ExplainAsync(node.OpenAsync().AsTask().WaitAsync(Bound));
        return node;
    }

    // Each entity with its revision, and what each index finds.
    private static string[] ContentsOf(ILatticeDatabase node)
    {
        var set = node.Set<UpdateItem>();
        var lines = new List<string>();
        foreach (var item in set.Enumerate())
        {
            Assert.True(set.TryGet(item.Id, out var read, out var revision));
            lines.Add($"{read.Id} {revision} {read.Login} {read.Home?.City} {string.Join(' ', read.Scores!)} {read.Data.Length}");
            Assert.Equal(item.Id, Assert.Single(set.Index("ByLogin").Find(IndexKey.Equal(read.Login))).Id);
            Assert.Contains(set.Index("ByCity").Find(IndexKey.Equal(read.Home!.City)), found => found.Id == item.Id);
        }

        for (var city = 0; city < 7; city++)
        {
            lines.Add($"city {city}: {string.Join(' ', set.Index("ByCity").Find(IndexKey.Equal($"city {city}")).Select(found => found.Id).Order())}");
        }

        lines.Sort(StringComparer.Ordinal);
        return [.. lines];
    }

    private static string KeyOf(int item) => $"item {item}";

    private sealed record Executed(LatticePosition Position, int[] Items);
}
