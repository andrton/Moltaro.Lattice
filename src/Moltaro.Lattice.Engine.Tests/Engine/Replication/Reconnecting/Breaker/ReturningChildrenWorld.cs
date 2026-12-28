using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failover;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Copies of one database with a master each, and children whose link leads them from one of these masters to another, or
// back, or nowhere for a while. Beside each copy the world keeps the numbers of the writes it holds in their order: those
// lists, and never a leadership, say whether a child may go on there or has to load again, and whether it holds the write of
// a position.
internal sealed class ReturningChildrenWorld(Random random) : IAsyncDisposable
{
    private const int MostStores = 4;

    private const int MostChildren = 3;

    private readonly List<Store> _stores = [];

    private readonly List<Child> _children = [];

    private readonly List<Given> _given = [];

    // The master of each write.
    private readonly Dictionary<int, EngineDatabase> _writers = [];

    private int _writes;

    public int Resumed { get; private set; }

    public int Reloaded { get; private set; }

    // The waits that began before a loss and ended after it, by how they ended.
    public int WaitsDone { get; private set; }

    public int WaitsRefused { get; private set; }

    public int RefusedAtOnce { get; private set; }

    public async Task StartAsync()
    {
        var store = new Store(new ControlledProvider(), []);
        _stores.Add(store);
        await LeadAsync(store);
        await WriteAsync(store);
        await ConnectAsync(store);
    }

    public async Task StepAsync()
    {
        var store = Any(_stores);
        switch (random.Next(11))
        {
            case 0:
                await CopyAsync(store);
                break;
            case 1:
                // Another master leads the same store, and its children come back to it.
                await store.Master!.DisposeAsync();
                await LeadAsync(store);
                foreach (var child in _children.Where(child => child.Source == store).ToList())
                {
                    await LeadAsync(child, store, cut: false);
                }

                break;
            case 2 or 3:
                await ConnectAsync(store);
                break;
            case 4 when _children.Count > 0:
                Lose(Any(_children));
                break;
            case 7 when _children.Count > 0:
                await FailOverAsync(Any(_children));
                break;
            case 5 or 6 when _children.Count > 0:
                await LeadAsync(Any(_children), store, cut: true);
                break;
            default:
                await WriteAsync(store);
                break;
        }

        await CheckAsync();
        foreach (var child in _children)
        {
            Await(child, Any(_given));
            Await(child, _given[^random.Next(1, Math.Min(_given.Count, 6) + 1)]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var child in _children)
        {
            await child.DisposeAsync();
        }

        foreach (var store in _stores)
        {
            await store.Master!.DisposeAsync();
        }
    }

    private async Task<Store> CopyAsync(Store store)
    {
        var copy = new Store(store.Provider.Copy(), [.. store.Writes]);
        _stores.Add(copy);
        await LeadAsync(copy);
        if (_stores.Count > MostStores)
        {
            await DropAsync(Any(_stores.Where(other => other != copy && other != store).ToList()));
        }

        return copy;
    }

    // The child waits for writes its master made after the copy that the child goes on with.
    private async Task FailOverAsync(Child child)
    {
        if (!child.Follows)
        {
            return;
        }

        var left = child.Source;
        Lose(child);
        var copy = await CopyAsync(left);
        var before = _given.Count;
        await WriteAsync(left);
        foreach (var given in _given.Skip(before).ToList())
        {
            Await(child, given);
        }

        await LeadAsync(child, copy, cut: false);
    }

    // The child stays without a master until it is led to one, and the masters write on meanwhile.
    private static void Lose(Child child)
    {
        if (child.Follows)
        {
            child.Link.Cut(refusing: true);
            child.Follows = false;
        }
    }

    // Where every wait begun so far stands, and what every child holds.
    private async Task CheckAsync()
    {
        foreach (var child in _children)
        {
            if (child.Follows)
            {
                await Eventually.AtAsync(child.Node, child.Source.Master!.Position);
                child.Writes = [.. child.Source.Writes];
            }

            Assert.Equal((ulong)child.Writes.Count, child.Node.Position.Sequence);
            Assert.Equal(child.Writes.Order(), Returning.KeysOf(child.Node).Select(key => (int)key));
            foreach (var wait in child.Waits.ToList())
            {
                if (Holds(child.Writes, wait.Given))
                {
                    await BoundedWait.ForAsync(wait.Task, $"The wait for {wait.Given.Position} of a child at {child.Node.Position}, which holds its write,");
                }

                if (child.Follows && IsLost(child, wait.Given))
                {
                    await Eventually.HoldsAsync(() => wait.Task.IsCompleted, $"A child at {child.Node.Position} still waits for {wait.Given.Position}, whose write it can never hold.");
                }

                if (!wait.Task.IsCompleted)
                {
                    continue;
                }

                child.Waits.Remove(wait);
                if (wait.Task.IsCompletedSuccessfully)
                {
                    Assert.True(Holds(child.Writes, wait.Given), $"A child at {child.Node.Position} took {wait.Given.Position}, whose write it does not hold, for one it applied.");
                    WaitsDone++;
                    continue;
                }

                Assert.Equal(LatticeErrorEnum.HistoryMismatch, Assert.IsType<LatticeException>(wait.Task.Exception!.InnerException).Error);
                WaitsRefused++;
            }
        }
    }

    // A wait that ends at the call is answered for the database the child has now; it can load another copy next.
    private void Await(Child child, Given given)
    {
        var waiting = child.Node.WaitForPositionAsync(given.Position, ReplicationNodes.BeyondTheBound).AsTask();
        if (waiting.IsCompletedSuccessfully)
        {
            Assert.True(Holds(child.Writes, given), $"A child at {child.Node.Position} took {given.Position}, whose write it does not hold, for one it applied.");
            return;
        }

        if (!waiting.IsFaulted)
        {
            child.Waits.Add(new Wait(given, waiting));
            return;
        }

        Assert.Equal(LatticeErrorEnum.HistoryMismatch, Assert.IsType<LatticeException>(waiting.Exception!.InnerException).Error);
        Assert.False(Holds(child.Writes, given), $"A child at {child.Node.Position} refused a wait for {given.Position}, whose write it holds.");
        RefusedAtOnce++;
    }

    private static async Task LeadAsync(Store store) => store.Master = await FailoverNodes.OpenMasterAsync(store.Provider);

    private async Task DropAsync(Store store)
    {
        foreach (var child in _children.Where(child => child.Source == store).ToList())
        {
            _children.Remove(child);
            await child.DisposeAsync();
        }

        _stores.Remove(store);
        await store.Master!.DisposeAsync();
    }

    private async Task ConnectAsync(Store store)
    {
        if (_children.Count == MostChildren)
        {
            var left = Any(_children);
            _children.Remove(left);
            await left.DisposeAsync();
        }

        var link = ReturningLink.Start(store.Master!.ListenUri!);
        // A child without a master asks again after the longest pause. Shorter ones use up the ports of the machine in a long run,
        // for each attempt ends in order and its port rests. The OpenTimeout ends an attempt that a closing master never answers.
        var node = await ReplicationNodes.OpenChildAsync(Returning.ChildOptions(link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(50), openTimeout: TimeSpan.FromSeconds(3)), new EngineTestInputs());
        _children.Add(new Child(node, link) { Source = store, Writes = [.. store.Writes] });
    }

    // The child finds this master next. It goes on there only if that master holds all the child holds, and loads its database
    // otherwise. The master is written to meanwhile at times.
    private async Task LeadAsync(Child child, Store store, bool cut)
    {
        // What it had applied at the end of the step before.
        var before = child.Writes;
        var level = before.SequenceEqual(store.Writes);
        child.Link.LeadTo(store.Master!.ListenUri!);
        child.Link.Refusing = false;
        var passes = child.Link.Passes.Count;
        if (child.Follows && cut)
        {
            child.Link.Cut();
        }

        var written = random.Next(2) == 0;
        var writing = written ? WriteAsync(store) : Task.CompletedTask;

        await Eventually.HoldsAsync(() =>
        {
            ReloadsOf.FailIfItStays(child.Link);
            return child.Link.Passes.Count > passes && child.Node.GetLocalStatus() is
            {
                State: LatticeDatabaseStateEnum.Ready,
                Connection: LatticeConnectionStateEnum.Connected,
                Reason: LatticeStatusReasonEnum.None,
            };
        }, () => $"The child does not follow the master it was led to. {Describe(child, passes)}");
        await writing;

        child.Follows = true;
        child.Source = store;
        if (ReloadsOf.HelloOf(child.Link.Passes[^1]).HoldsDatabase)
        {
            Assert.True(before.SequenceEqual(store.Writes.Take(before.Count)), $"A child at {child.Node.Position} went on at a master that does not hold its writes.");
            Resumed++;
        }
        else
        {
            Assert.True(written || !level, $"A child at {child.Node.Position} loaded again from a master at the same position.");
            Reloaded++;
        }
    }

    private async Task WriteAsync(Store store)
    {
        for (var count = random.Next(1, 4); count > 0; count--)
        {
            var piece = ++_writes;
            var result = await store.Master!.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(piece, 8));
            store.Writes.Add(piece);
            _writers.Add(piece, store.Master);
            Assert.Equal((ulong)store.Writes.Count, result.Position.Sequence);
            _given.Add(new Given(result.Position, piece, store.Master));
        }
    }

    private static string Describe(Child child, int passes)
    {
        var status = child.Node.GetLocalStatus();
        var last = child.Link.Passes[^1];
        return $"It is {status.State} and {status.Connection} for {status.Reason}, after {child.Link.Attempts} attempts and {child.Link.Passes.Count} passes, {passes} of them before; the last pass: " +
            $"{string.Join(' ', last.FromChild.Select(frame => frame.Kind))} / {string.Join(' ', last.FromMaster.Select(frame => frame.Kind))}.";
    }

    // The child knows the master that wrote it by another write, and follows a later one that has not this write. Of a master it
    // does not know it cannot say so, and the wait goes on (docs/decisions/session-consistency.md).
    private bool IsLost(Child child, Given given) =>
        !Holds(child.Writes, given) && given.By != child.Source.Master && child.Writes.Any(write => _writers[write] == given.By);

    private static bool Holds(List<int> writes, Given given) =>
        given.Position.Sequence <= (ulong)writes.Count && writes[(int)given.Position.Sequence - 1] == given.Write;

    private T Any<T>(IReadOnlyList<T> from) => from[random.Next(from.Count)];

    // A write, and the master that wrote it.
    private sealed record Given(LatticePosition Position, int Write, EngineDatabase By);

    private sealed record Wait(Given Given, Task Task);

    // A copy of the database, the numbers of the writes it holds, and the master that leads it.
    private sealed class Store(ControlledProvider provider, List<int> writes)
    {
        public ControlledProvider Provider { get; } = provider;

        public List<int> Writes { get; } = writes;

        public EngineDatabase? Master { get; set; }
    }

    // A child, the store of the master its link leads to, whether it follows that one, and the writes it holds.
    private sealed class Child(EngineDatabase node, ReturningLink link) : IAsyncDisposable
    {
        public EngineDatabase Node { get; } = node;

        public ReturningLink Link { get; } = link;

        public required Store Source { get; set; }

        public bool Follows { get; set; } = true;

        public required List<int> Writes { get; set; }

        public List<Wait> Waits { get; } = [];

        public async ValueTask DisposeAsync()
        {
            var waiting = Waits.Where(wait => !wait.Task.IsCompleted).ToList();
            await Node.DisposeAsync();
            await Link.DisposeAsync();
            foreach (var wait in waiting)
            {
                await Assert.ThrowsAnyAsync<Exception>(() => wait.Task.WaitAsync(Bound));
                Assert.False(wait.Task.IsCompletedSuccessfully, $"The wait for {wait.Given.Position} succeeded by a close.");
            }
        }
    }
}
