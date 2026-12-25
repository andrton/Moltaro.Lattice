using System.Collections.Concurrent;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// A master and children that lose it again and again at any byte, while every node writes. Each write appends its own
// number to an item, so that the lists of the items say which writes ran, in which order and how often.
internal sealed class WritesOverLosses(int seed, ILatticePersistenceProvider? store = null) : IAsyncDisposable
{
    private const int Children = 3;

    private const int WritersOfAChild = 3;

    private const int Items = 9;

    private readonly List<FailingLink> _links = [];

    private readonly List<EngineDatabase> _children = [];

    private readonly ConcurrentDictionary<int, Executed> _executed = [];

    private readonly ConcurrentBag<int> _refused = [];

    private EngineDatabase _master = null!;

    private int _numbers;

    private int _unknown;

    private int _waits;

    private volatile bool _writing = true;

    public string Describe() =>
        $"seed {seed}: {_links.Sum(link => link.Connections)} connections, {_executed.Count} writes ran, {_refused.Count} did not, {_unknown} times an outcome was unknown, {_waits} waits on another node";

    public int Unknown => _unknown;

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
            var link = FailingLink.Start(_master.ListenUri!, unchecked((seed * 397) + child));
            _links.Add(link);
            _children.Add(await ReplicationNodes.OpenChildAsync(
                Returning.ChildOptions(link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(8)), new EngineTestInputs()));
        }
    }

    // Writes on every node for the time given, while the links fail, and then until each write has an outcome.
    public async Task RunAsync(TimeSpan time)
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
        await Task.WhenAny(Task.WhenAll(writers), Task.Delay(time));
        _writing = false;
        _links.ForEach(link => link.Mend());
        await BoundedWait.ForAsync(Task.WhenAll(writers), "The writes over the losses", 2 * Bound, Describe);
    }

    // Every node holds every write that ran once, in the order of the positions, and none that was refused; so does the store.
    public async Task ExpectAsync()
    {
        foreach (var child in _children)
        {
            await Eventually.AtAsync(child, _master.Position);
            await Eventually.HoldsAsync(() => child.GetLocalStatus() is { Connection: LatticeConnectionStateEnum.Connected, Reason: LatticeStatusReasonEnum.None },
                () => $"A child is {child.GetLocalStatus().Connection} for {child.GetLocalStatus().Reason}. {Describe()}");
        }

        var refused = _refused.ToHashSet();
        for (var item = 0; item < Items; item++)
        {
            var expected = _executed.Where(write => write.Value.Items.Contains(item)).OrderBy(write => write.Value.Position.Sequence).Select(write => write.Key).ToArray();
            var actual = _master.Set<UpdateItem>().Get(KeyOf(item))!.Scores!;
            Assert.True(expected.SequenceEqual(actual), $"Item {item}. {Describe()}. Ran twice: [{string.Join(' ', actual.GroupBy(number => number).Where(group => group.Count() > 1).Select(group => group.Key))}], refused and ran: [{string.Join(' ', actual.Where(refused.Contains))}], lost: [{string.Join(' ', expected.Except(actual))}].");
        }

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
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writing = false;
        foreach (var child in _children)
        {
            await child.DisposeAsync();
        }

        foreach (var link in _links)
        {
            await link.DisposeAsync();
        }

        if (_master is not null)
        {
            await _master.DisposeAsync();
        }
    }

    private async Task WriteAsync(EngineDatabase node, Random random)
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
    private async Task InsertAndDeleteAsync(EngineDatabase node, int number)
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
                return await submit(repeat).AsTask().WaitAsync(2 * Bound);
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
                    return null;
                }
            }

            await Task.Delay(1);
        }
    }

    private static ValueTask<LatticeWriteResult> AppendAsync(EngineDatabase node, int number, int[] items, LatticeOperationId? repeat, CancellationToken token)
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

    private static LatticeUpdate UpdateOf(EngineDatabase node, int number, int item)
    {
        var update = node.Set<UpdateItem>().CreateUpdate(KeyOf(item));
        update.ListAppend("Scores", number);
        update.Assign("Login", $"{item} {number}");
        update.Assign("Home.City", $"city {number % 7}");
        return update;
    }

    private void ExpectHeld(EngineDatabase node, int number, int[] items, string which)
    {
        foreach (var item in items)
        {
            Assert.True(node.Set<UpdateItem>().Get(KeyOf(item))!.Scores!.Contains(number), $"Item {item} on {which} does not hold the write {number}. {Describe()}");
        }
    }

    private Task<EngineDatabase> OpenMasterAsync() =>
        ReplicationNodes.OpenMasterAsync(store is null ? ReplicationNodes.MasterOptions(UpdateSchema.Schema, MasterAndChild.Loopback) : new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceProvider = store,
            Schema = UpdateSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
        }, new EngineTestInputs());

    // Each entity with its revision, and what each index finds.
    private static string[] ContentsOf(EngineDatabase node)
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
