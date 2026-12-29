using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Lanes;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading.Breaker;

// Probes against "a child closes at every moment of its reloads, whoever waits in it, and leaves nothing behind". Its
// connections fail at any byte and its master keeps nothing for it, so it loads again and again while its application calls
// it in every way. The seed gives the failures and the moment of the close; the threads decide the step it meets.
public sealed class ClosedDuringReloadsProbes(ITestOutputHelper output)
{
    // Raised by hand for a long run.
    private static readonly int Rounds = LongRun.Number("LATTICE_BREAKER_ROUNDS", 15);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_BREAKER_SEED", 1);

    // Less than two rounds, so that a child that was away for two of them loads again.
    private const long KeptForAChild = 256 * 1024;

    // Far above what a close takes here, and below every timeout of the child that could end it instead.
    private static readonly TimeSpan CloseBound = TimeSpan.FromSeconds(20);

    // The loads of the children that take no read any more.
    private int _endedLoads;

    // The searches that missed entries a round moved while they ran.
    private int _shortSearches;

    [Fact]
    public async Task A_child_closed_at_any_moment_of_its_reloads_by_several_callers_ends_with_everything_it_began_and_holds_nothing()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = ReloadSchema.Schema,
            ListenUri = MasterAndChild.Loopback,
            PendingDeliveryByteLimit = KeptForAChild,
        }, new EngineTestInputs());
        await ReloadSchema.WriteRoundAsync(master, 1);
        var states = new SortedDictionary<string, int>();
        var steps = new SortedDictionary<string, int>();
        try
        {
            for (var seed = FirstSeed; seed < FirstSeed + Rounds; seed++)
            {
                try
                {
                    await CloseAsync(master, seed, states, steps);
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException($"Seed {seed}: {exception.Message}", exception);
                }
            }
        }
        finally
        {
            output.WriteLine($"Closed in {Told(states)}, after {Told(steps)}; {_shortSearches} searches missed entries a round moved.");
        }

        await Returning.MasterServesAsync(master, 0);
        Assert.True(Rounds < 10 || steps.Count > 1, "Every close met the same step of a reload.");
    }

    private async Task CloseAsync(EngineDatabase master, int seed, SortedDictionary<string, int> states, SortedDictionary<string, int> steps)
    {
        var random = new Random(seed);
        var memory = new CountingNativeAllocator();
        var last = "no step";
        var begins = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = FailingLink.Start(master.ListenUri!, seed, TimeSpan.FromMilliseconds(30), damages: true);

        // Not disposed when the round fails: that would wait for the close that hangs. Its reads wait for a load beyond every bound.
        var options = Returning.ChildOptions(link.Address, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(6), reloadRead: TimeSpan.FromDays(1));
        var child = await ReplicationNodes.OpenChildAsync(options, new EngineTestInputs
        {
            Allocator = memory,
            AtReloadStep = step =>
            {
                Volatile.Write(ref last, step.ToString());

                if (step == ReloadStepEnum.Marked)
                {
                    Interlocked.Increment(ref _endedLoads);
                }

                begins.TrySetResult();
            },
        });
        link.Fail();
        using var stopped = new CancellationTokenSource();
        var writing = WriteAsync(master, stopped.Token);
        var reads = new EntryReads(child);
        var begun = Enumerable.Range(0, 14).Select(number => OwnThread.Run(() => Operate(child, reads, new Random(HashCode.Combine(seed, number)), number))).ToArray();
        await begins.Task.WaitAsync(Bound);
        await Task.Delay(TimeSpan.FromMicroseconds(random.Next(0, 60_000)));

        Add(states, child.State.ToString());
        Add(steps, Volatile.Read(ref last));
        var closing = Enumerable.Range(0, 3).Select(_ => Task.Run(() => child.CloseAsync().AsTask())).ToList();
        if (random.Next(2) == 0)
        {
            // It gives up the wait and not the close.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await child.CloseAsync(new CancellationToken(canceled: true));
                Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
                throw new OperationCanceledException("The child had closed.");
            });
        }

        await BoundedWait.ForAsync(Task.WhenAll(closing), $"The close of a child in {child.State} after {last}", CloseBound);
        await BoundedWait.ForAsync(Task.WhenAll(begun), "What the closed child had begun", CloseBound);
        await stopped.CancelAsync();
        await writing;
        Assert.True(child.FollowingTask is null or { IsCompleted: true }, "The closed child follows its master.");
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        memory.ExpectEverythingReturned();
        Assert.Equal(0, child.Budget.Charged);
    }

    // Goes on until the child is closed, over everything it is refused meanwhile.
    private void Operate(EngineDatabase child, EntryReads reads, Random random, int number)
    {
        while (true)
        {
            try
            {
                OperateOnce(child, reads, random, number);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (LatticeException exception) when (exception is { Error: LatticeErrorEnum.SynchronizationTimeout, CommittedPosition: not null })
            {
                // The master has the note, and the child closed before it could confirm it.
            }
            catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome)
            {
                // Its load has ended, or the child has lost its master or closes.
                Thread.Sleep(1);
            }
        }
    }

    private void OperateOnce(EngineDatabase child, EntryReads reads, Random random, int number)
    {
        switch (number)
        {
            case 0:
                OwnThread.Wait(child.Locks.AcquireExclusiveAsync("one for all"));
                break;
            case 1:
                OwnThread.Wait(child.WaitForPositionAsync(Returning.Ahead(child.Position, 1_000_000), ReplicationNodes.BeyondTheBound));
                break;
            case 2 or 3:
                // The reload waits for the callback, and so does the close.
                reads.BeginView(byName: number == 3, () => Thread.Sleep(random.Next(8))).GetAwaiter().GetResult();
                break;
            case 4:
                ReloadSchema.WriteNoteAsync(child, random.NextInt64(1_000, long.MaxValue)).GetAwaiter().GetResult();
                break;
            default:
                Read(child, reads, EntryReads.Kinds.ElementAt(random.Next(EntryReads.Kinds.Count())));
                break;
        }
    }

    // A read beside which nothing was applied finds one round, whole. Another may find entries of several rounds, and a search
    // through ByArea may miss those that a round, which changes their indexed values, moved while it ran (ILatticeIndex). The
    // position is unknown while the child loads: a read that begins then waits for the load, and is one of the others.
    private void Read(EngineDatabase child, EntryReads reads, string kind)
    {
        var before = child.GetLocalStatus().Position;
        var found = EntryReads.LazyKinds.Contains(kind) ? ReadByStep(reads, kind) : reads.Read(kind);
        var after = child.GetLocalStatus().Position;

        if (before is not null && after == before)
        {
            EntryReads.ExpectRound(kind, found.FirstOrDefault(), found);
            return;
        }

        var count = EntryReads.CountOf(kind);

        if (EntryReads.IsByArea(kind) && found.Length < count)
        {
            Interlocked.Increment(ref _shortSearches);
            return;
        }

        Assert.True(found.Length == count, $"The read '{kind}' found {found.Length} entries of the rounds {string.Join(' ', found.Distinct())}, not {count}, between the positions '{before}' and '{after}'.");
    }

    // No step of a lazy read goes on over the end of its load. The first may wait for a load, so the ends count from there on.
    // An end is told a moment after the load takes no read any more, and a step between the two is not judged here.
    private long[] ReadByStep(EntryReads reads, string kind)
    {
        using var steps = reads.Start(kind);
        var moved = steps.MoveNext();
        var endedAtFirst = Volatile.Read(ref _endedLoads);
        var found = new List<long>();

        while (moved)
        {
            found.Add(ReloadSchema.RoundOf(steps.Current));
            var ended = Volatile.Read(ref _endedLoads);
            moved = steps.MoveNext();

            if (ended != endedAtFirst)
            {
                Assert.Fail($"The read '{kind}' went on over the end of its load: it had found {found.Count} entries, and its next step {(moved ? "returned another" : "said there is no more")}. {endedAtFirst} loads had ended after its first step and {ended} before this one.");
            }
        }

        return [.. found];
    }

    private static async Task WriteAsync(EngineDatabase master, CancellationToken stopped)
    {
        for (var round = 2L; !stopped.IsCancellationRequested; round++)
        {
            await ReloadSchema.WriteRoundAsync(master, round);
            await Task.Delay(8, CancellationToken.None);
        }
    }

    private static void Add(SortedDictionary<string, int> counts, string name) => counts[name] = counts.GetValueOrDefault(name) + 1;

    private static string Told(SortedDictionary<string, int> counts) => string.Join(", ", counts.Select(count => $"{count.Value} {count.Key}"));
}
