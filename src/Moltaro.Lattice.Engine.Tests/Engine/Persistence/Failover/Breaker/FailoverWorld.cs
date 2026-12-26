using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.FailoverNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover.Breaker;

// Copies of one database, the masters that lead them one after another or side by side, and children, some of which lost
// their master. Beside each copy the world keeps the writes it holds in their order, taken from the results of the writes
// and never from the leaderships: that list alone says whether a node holds the write a position was given for.
internal sealed class FailoverWorld(Random random) : IAsyncDisposable
{
    private const int MostStores = 5;

    private const int MostChildren = 4;

    private readonly List<Store> _stores = [];

    private readonly List<Child> _children = [];

    // Every position a write returned, with the number of its write.
    private readonly List<Given> _given = [];

    private int _writes;

    // How often a wait was done, was refused, and was left waiting by a child: a run that never saw one of them proves little.
    public int Done { get; private set; }

    public int Refused { get; private set; }

    public int Waiting { get; private set; }

    public async Task StartAsync()
    {
        var store = new Store(new ControlledProvider(), []);
        _stores.Add(store);
        await OpenAsync(store);
        await WriteAsync(store);
    }

    public async Task StepAsync()
    {
        var open = _stores.Where(store => store.Master is not null).ToList();
        var closed = _stores.Where(store => store.Master is null).ToList();
        switch (random.Next(12))
        {
            case 0 or 1 when closed.Count > 0:
                await OpenAsync(Any(closed));
                break;
            case 2 when closed.Count > 0:
                await FailToOpenAsync(Any(closed));
                break;
            case 3 when open.Count > 0:
                await CloseAsync(Any(open));
                break;
            case 4 or 5:
                // The test provider learns its catalog at an open, so a copy that no master opened yet is not copied further.
                var source = Any(_stores);
                if (source.Provider.OpenCalls > 0)
                {
                    await CopyAsync(source);
                }

                break;
            case 6 when open.Count > 0:
                await ConnectAsync(Any(open));
                break;
            case 7 when open.Count > 0:
                await RepeatAsync(Any(open));
                break;
            case 8 when open.Count > 0:
                await Any(open).Master!.CheckpointAsync();
                break;
            default:
                if (open.Count > 0)
                {
                    await WriteAsync(Any(open));
                }

                break;
        }
    }

    // Asks every node for every position given out so far.
    public async Task CheckAsync()
    {
        foreach (var store in _stores.Where(store => store.Master is not null))
        {
            foreach (var given in _given)
            {
                if (Holds(store.Writes, given))
                {
                    ExpectApplied(store.Master!, given.Position);
                    Done++;
                }
                else
                {
                    ExpectRefusedAtOnce(store.Master!, given.Position);
                    Refused++;
                }
            }
        }

        foreach (var child in _children)
        {
            if (child.Kept is null)
            {
                await child.Node.WaitForPositionAsync(child.Source.Master!.Position).AsTask().WaitAsync(Bound);
            }

            foreach (var given in _given)
            {
                await CheckAsync(child, given);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var child in _children)
        {
            await child.DisposeAsync();
        }

        foreach (var store in _stores.Where(store => store.Master is not null))
        {
            await store.Master!.DisposeAsync();
        }
    }

    private async Task CheckAsync(Child child, Given given)
    {
        if (Holds(child.Kept ?? child.Source.Writes, given))
        {
            ExpectApplied(child.Node, given.Position);
            Done++;
            return;
        }

        using var stop = new CancellationTokenSource();
        var waiting = child.Node.WaitForPositionAsync(given.Position, ReplicationNodes.BeyondTheBound, stop.Token).AsTask();
        Assert.False(waiting.IsCompletedSuccessfully, $"A child at {child.Node.Position} took {given.Position}, whose write it does not hold, for one it applied.");
        if (waiting.IsCompleted)
        {
            var error = Assert.IsType<LatticeException>(waiting.Exception!.InnerException).Error;
            Assert.True(error == LatticeErrorEnum.HistoryMismatch, $"The wait ended with {error}.");
            Refused++;
            return;
        }

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Bound));
        Waiting++;
    }

    private async Task OpenAsync(Store store)
    {
        store.Master = await OpenMasterAsync(store.Provider);

        // Until it writes, a master is at the position its last write gave out, whichever leadership wrote it.
        if (store.Writes.Count > 0)
        {
            Assert.Equal(_given.Single(given => given.Write == store.Writes[^1]).Position, store.Master.Position);
        }
    }

    // The provider took the leadership and the open failed after that: the engine refused the line it was given.
    private static async Task FailToOpenAsync(Store store)
    {
        store.Provider.GivenHead = head => head with { Leaderships = default };
        var refused = await Assert.ThrowsAsync<LatticeException>(() => OpenMasterAsync(store.Provider));
        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
        store.Provider.GivenHead = null;
    }

    private async Task CloseAsync(Store store)
    {
        await store.Master!.DisposeAsync();
        store.Master = null;
        foreach (var child in _children.Where(child => child.Source == store && child.Kept is null))
        {
            await Eventually.HoldsAsync(() => child.Node.GetLocalStatus().Connection == LatticeConnectionStateEnum.Disconnected,
                "A child did not notice that its master closed.");
            child.Kept = [.. store.Writes.Take((int)child.Node.Position.Sequence)];
        }
    }

    // A standby, a backup, or the store another master goes on with while the one of the original still runs.
    private async Task CopyAsync(Store store)
    {
        _stores.Add(new Store(store.Provider.Copy(), [.. store.Writes]));
        if (_stores.Count > MostStores)
        {
            var dropped = _stores[random.Next(_stores.Count - 1)];
            if (dropped.Master is not null)
            {
                await CloseAsync(dropped);
            }

            _stores.Remove(dropped);
        }
    }

    private async Task ConnectAsync(Store store)
    {
        if (_children.Count == MostChildren)
        {
            var left = Any(_children);
            _children.Remove(left);
            await left.DisposeAsync();
        }

        // The link gives the child no other connection, so that one that lost its master stays without it.
        var link = new LoopbackLink(store.Master!.ListenUri!, LoopbackLink.CopyAsync);
        _children.Add(new Child(await ReplicationNodes.OpenChildAsync(link.Address), store, link));
    }

    private async Task WriteAsync(Store store)
    {
        for (var count = random.Next(1, 4); count > 0; count--)
        {
            var piece = ++_writes;
            var result = await NodeOf(store).Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(piece, 8));
            Take(store, result, piece);
        }
    }

    // A repeat of a write the store holds reports the position of its original. One of a write that a failover lost is
    // executed again and has a position of its own.
    private async Task RepeatAsync(Store store)
    {
        var original = Any(_given);
        var held = _given.LastOrDefault(given => given.Operation == original.Operation && Holds(store.Writes, given));
        var repeated = await NodeOf(store).Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(original.Piece, 8), original.Operation);
        if (held is not null)
        {
            Assert.Equal(held.Position, repeated.Position);
            Assert.Equal(held.Position, (await NodeOf(store).GetOperationStatusAsync(original.Operation)).Result!.Value.Position);
            return;
        }

        ++_writes;
        Take(store, repeated, original.Piece);
    }

    private void Take(Store store, LatticeWriteResult result, int piece)
    {
        store.Writes.Add(_writes);
        Assert.Equal((ulong)store.Writes.Count, result.Position.Sequence);
        Assert.DoesNotContain(_given, given => given.Position == result.Position);
        _given.Add(new Given(result.Position, _writes, piece, result.OperationId));
    }

    // The master of the store, or a child that follows it.
    private EngineDatabase NodeOf(Store store) =>
        Any([store.Master!, .. _children.Where(child => child.Source == store && child.Kept is null).Select(child => child.Node)]);

    private static bool Holds(List<int> writes, Given given) =>
        given.Position.Sequence <= (ulong)writes.Count && writes[(int)given.Position.Sequence - 1] == given.Write;

    private T Any<T>(IReadOnlyList<T> from) => from[random.Next(from.Count)];

    private sealed record Given(LatticePosition Position, int Write, int Piece, LatticeOperationId Operation);

    // A copy of the database, the numbers of the writes it holds, and its master while one leads it.
    private sealed class Store(ControlledProvider provider, List<int> writes)
    {
        public ControlledProvider Provider { get; } = provider;

        public List<int> Writes { get; } = writes;

        public EngineDatabase? Master { get; set; }
    }

    // A child of the master of a store; the writes it kept once it has lost that master.
    private sealed class Child(EngineDatabase node, Store source, LoopbackLink link) : IAsyncDisposable
    {
        public EngineDatabase Node { get; } = node;

        public Store Source { get; } = source;

        public List<int>? Kept { get; set; }

        public async ValueTask DisposeAsync()
        {
            await Node.DisposeAsync();
            await link.DisposeAsync();
        }
    }
}
