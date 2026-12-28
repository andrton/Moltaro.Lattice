using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.PartialUpdates;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Breaker;

// Probes against "a write given the LockLostToken of a lock never lands after a write of a later holder, whatever became
// of the connection of the first" and "a lost lock is free again". Each holder appends the number of its grant to one
// item, so the list of the item says whose writes landed between whose.
public sealed class LocksOverLossesProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Runs = LongRun.Number("LATTICE_BREAKER_RUNS", 2);

    private static readonly int Seconds = LongRun.Number("LATTICE_BREAKER_SECONDS", 2);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    private const int Children = 3;

    private const string Key = "guarded";

    // Of the master, for a child that follows, where a load stops for longer.
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<int, bool> _shared = [];

    private int _grants;

    private int _lost;

    private int _unknown;

    private volatile bool _running;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(FirstSeed, Runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public Task No_write_of_a_lost_lock_lands_among_the_writes_of_a_later_holder_and_every_lock_is_free_at_the_end(int seed) => RunAsync(seed, reloads: false);

    // The master keeps next to nothing for a lost child.
    [Theory]
    [MemberData(nameof(Seeds))]
    public Task The_same_holds_when_a_child_that_lost_its_master_loads_the_database_again(int seed) => RunAsync(seed, reloads: true);

    [Theory]
    [MemberData(nameof(Seeds))]
    public Task The_same_holds_when_its_loads_stop_for_longer_than_the_master_waits_for_a_child_that_follows(int seed) => RunAsync(seed, reloads: true, stops: true);

    private async Task RunAsync(int seed, bool reloads, bool stops = false)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = UpdateSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
            PendingDeliveryByteLimit = (reloads, stops) switch
            {
                (_, true) => 4 * 1024,
                (true, _) => 1,
                _ => null,
            },
            SlowPeerTimeout = stops ? ShortTimeout : new LatticeDatabaseOptions().SlowPeerTimeout,
        }, new EngineTestInputs());
        var loadedAgain = 0;
        var guarded = UpdateSchema.Item(Key);
        guarded.Scores = [];
        await master.Set<UpdateItem>().InsertAsync(guarded);
        var links = new List<FailingLink>();
        var nodes = new List<EngineDatabase> { master };
        try
        {
            for (var child = 0; child < Children; child++)
            {
                links.Add(FailingLink.Start(master.ListenUri!, unchecked((seed * 397) + child), TimeSpan.FromMilliseconds(200)));
                var pause = stops ? new LoadPauses(new Random(HashCode.Combine(seed, child, 2)), 2 * ShortTimeout) : null;
                nodes.Add(await ReplicationNodes.OpenChildAsync(
                    Returning.ChildOptions(links[child].Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(4)), new EngineTestInputs
                    {
                        AtReloadStep = step =>
                        {
                            if (step == ReloadStepEnum.Published)
                            {
                                Interlocked.Increment(ref loadedAgain);
                            }

                            pause?.Reach(step);
                        },
                        BeforeChildPreparationMember = _ => pause?.Step(),
                        BeforeChildSendAdmission = _ => pause?.Step(),
                        BeforeChildFollowing = pause is null ? null : pause.BeforeFollowing,
                    }));
            }

            // A child that has to load again after every loss stands for a moment only. Behind several holders on the master it
            // would hardly ever get the lock, and so lose none.
            _running = true;
            var holders = nodes.SelectMany((node, place) => Enumerable.Range(0, reloads && place == 0 ? 1 : 3).Select(holder =>
                Task.Run(() => HoldAsync(node, new Random(HashCode.Combine(seed, place, holder)))))).ToList();
            links.ForEach(link => link.Fail());
            await Task.WhenAny(Task.WhenAll(holders), Task.Delay(TimeSpan.FromSeconds(Seconds)));
            await Eventually.HoldsAsync(() => holders.Any(holder => holder.IsFaulted) || (Volatile.Read(ref _lost) > 0 && Volatile.Read(ref _unknown) > 0),
                () => $"No lock was lost, or no outcome was unknown: {_grants} grants, {_lost} lost, {_unknown} unknown.");
            _running = false;
            links.ForEach(link => link.Mend());
            await BoundedWait.ForAsync(Task.WhenAll(holders), "The holders of the lock", 2 * Bound);

            foreach (var node in nodes)
            {
                await FreeAsync(node);
            }
        }
        finally
        {
            _running = false;
            foreach (var node in nodes.Skip(1))
            {
                await node.DisposeAsync();
            }

            foreach (var link in links)
            {
                await link.DisposeAsync();
            }
        }

        var written = master.Set<UpdateItem>().Get(Key)!.Scores!;
        output.WriteLine($"seed {seed}: {links.Sum(link => link.Connections)} connections, {loadedAgain} reloads, {_grants} grants, {_lost} lost, {written.Count} writes landed, {_unknown} with an unknown outcome.");
        Assert.True(!reloads || loadedAgain > 0, "No child has loaded again.");
        ExpectApart(written);
    }

    // The connection that stands when the link is mended can fail once more.
    private static async Task FreeAsync(EngineDatabase node)
    {
        using var patience = new CancellationTokenSource(Bound);
        while (true)
        {
            try
            {
                await using var free = await node.Locks.AcquireExclusiveAsync(Key, patience.Token);
                return;
            }
            catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.Unavailable)
            {
                await Task.Delay(1, patience.Token);
            }
        }
    }

    // Between the first and the last write of a grant no write of another one lands, unless both are shared.
    private void ExpectApart(List<int> written)
    {
        foreach (var grant in written.Distinct())
        {
            var among = written[written.IndexOf(grant)..written.LastIndexOf(grant)].Where(other => other != grant && !(_shared[grant] && _shared[other])).Distinct().ToList();
            Assert.True(among.Count == 0, $"Among the writes of the grant {grant} ({(_shared[grant] ? "shared" : "exclusive")}) are writes of {string.Join(", ", among)}: {string.Join(' ', written.Skip(Math.Max(0, written.IndexOf(grant) - 3)).Take(20))}.");
        }
    }

    private async Task HoldAsync(EngineDatabase node, Random random)
    {
        while (_running)
        {
            var shared = random.Next(3) == 0;
            var patience = TimeSpan.FromMilliseconds(random.Next(1, 100));
            ILatticeLockHandle? handle;
            try
            {
                handle = await (shared ? node.Locks.TryAcquireSharedAsync(Key, patience) : node.Locks.TryAcquireExclusiveAsync(Key, patience)).AsTask().WaitAsync(Bound);
            }
            catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome)
            {
                await Task.Delay(1);
                continue;
            }

            if (handle is null)
            {
                continue;
            }

            await using (handle)
            {
                var grant = Interlocked.Increment(ref _grants);
                _shared[grant] = shared;

                // Some at once and some one after another; the last ones after the loss as well.
                for (var turn = random.Next(1, 4); turn > 0; turn--)
                {
                    await Task.WhenAll(Enumerable.Range(0, random.Next(1, 4)).Select(_ => WriteAsync(node, grant, handle.LockLostToken)));
                    if (random.Next(3) == 0)
                    {
                        await Task.Delay(random.Next(1, 20));
                    }
                }

                if (handle.LockLostToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _lost);
                }
            }
        }
    }

    private async Task WriteAsync(EngineDatabase node, int grant, CancellationToken lockLost)
    {
        var update = node.Set<UpdateItem>().CreateUpdate(Key);
        update.ListAppend("Scores", grant);
        try
        {
            await update.CommitAsync(lockLost).AsTask().WaitAsync(2 * Bound, CancellationToken.None);
        }
        catch (LatticeException exception) when (exception.Error == LatticeErrorEnum.IndeterminateOutcome)
        {
            Interlocked.Increment(ref _unknown);
        }
        catch (Exception exception) when (exception is OperationCanceledException or LatticeException { Error: LatticeErrorEnum.Unavailable })
        {
            // It did not run.
        }
    }
}
