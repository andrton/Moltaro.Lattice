using Moltaro.Lattice.Engine.Child.Following;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.LoadingUnderWrites.Breaker;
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

    // Of the master, for a child that follows, where a load stops for longer.
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(100);

    // The last round written. None is written twice, whichever child is there to see it: they all have one master.
    private long _round;

    // The loads of the children that take no read any more.
    private int _endedLoads;

    // The searches that missed entries a round moved while they ran.
    private int _shortSearches;

    // A child stops at the steps between the end of its base and its first confirmation in half of the cases, so that most of
    // its closes come there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_closed_at_any_moment_of_its_reloads_by_several_callers_ends_with_everything_it_began_and_holds_nothing(bool stops)
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = ReloadSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
            PendingDeliveryByteLimit = KeptForAChild,
            SlowPeerTimeout = stops ? ShortTimeout : new LatticeDatabaseOptions().SlowPeerTimeout,
        }, new EngineTestInputs());
        await ReloadSchema.WriteRoundAsync(master, ++_round);
        var states = new SortedDictionary<string, int>();
        var steps = new SortedDictionary<string, int>();
        try
        {
            for (var seed = FirstSeed; seed < FirstSeed + Rounds; seed++)
            {
                try
                {
                    await CloseAsync(master, seed, stops, states, steps);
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

    private async Task CloseAsync(EngineDatabase master, int seed, bool stops, SortedDictionary<string, int> states, SortedDictionary<string, int> steps)
    {
        var random = new Random(seed);
        var memory = new CountingNativeAllocator();
        var last = "no step";
        var begins = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pause = stops ? new LoadPauses(new Random(HashCode.Combine(seed, 2)), 2 * ShortTimeout) : null;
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
                pause?.Reach(step);
            },
            BeforeChildPreparationMember = _ => pause?.Step(),
            BeforeChildSendAdmission = _ => pause?.Step(),
            BeforeChildFollowing = pause is null ? null : pause.BeforeFollowing,
        });
        link.Fail();
        // Not disposed: the loops of a round that failed may still be ending by it.
        var stopped = new CancellationTokenSource();
        var writing = WriteAsync(master, stopped.Token);
        var reads = new EntryReads(child);
        var begun = Enumerable.Range(0, 14).Select(number => OwnThread.Run(() => Operate(child, reads, new Random(HashCode.Combine(seed, number)), number, stopped.Token))).ToArray();

        try
        {
            await begins.Task.WaitAsync(Bound);
            await Task.Delay(TimeSpan.FromMicroseconds(random.Next(0, 60_000)));

            Add(states, child.State.ToString());
            Add(steps, Volatile.Read(ref last));
            var closing = Enumerable.Range(0, 3).Select(_ => Task.Run(() => child.CloseAsync().AsTask())).ToList();
            if (random.Next(2) == 0)
            {
                // It gives up the wait and not the close. A child that has closed already leaves it nothing to give up.
                try
                {
                    await BoundedWait.ForAsync(OwnThread.Run(() => child.CloseAsync(new CancellationToken(canceled: true))), "A close that gives up its wait", CloseBound);
                }
                catch (OperationCanceledException)
                {
                }

                Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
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
        catch
        {
            // A round that failed leaves no loop behind: the token ends their waits, and the close, which may hang, their reads.
            // Either may wait for a lock of the child, so neither runs on this thread or is awaited: the failure is told first.
            _ = stopped.CancelAsync();
            _ = OwnThread.Run(() => child.CloseAsync());
            throw;
        }
    }

    // Goes on until the child is closed, over everything it is refused meanwhile, or until a round that failed is stopped.
    private void Operate(EngineDatabase child, EntryReads reads, Random random, int number, CancellationToken stopped)
    {
        while (!stopped.IsCancellationRequested)
        {
            try
            {
                OperateOnce(child, reads, random, number, stopped);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (LatticeException exception) when (exception is { Error: LatticeErrorEnum.SynchronizationTimeout, CommittedPosition: not null })
            {
                // The master has the note, and the close of the child ended its wait to confirm it. Only a fault or the bound of
                // the tests could end it otherwise.
                Assert.True(child.State == LatticeDatabaseStateEnum.Closed, $"The child is {child.State} and could not confirm a write: {exception.Message}");
            }
            catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome)
            {
                // Its load has ended, or the child has lost its master or closes.
                Thread.Sleep(1);
            }
        }
    }

    private void OperateOnce(EngineDatabase child, EntryReads reads, Random random, int number, CancellationToken stopped)
    {
        switch (number)
        {
            case 0:
                OwnThread.Wait(child.Locks.AcquireExclusiveAsync("one for all", stopped));
                break;
            case 1:
                OwnThread.Wait(child.WaitForPositionAsync(Returning.Ahead(child.Position, 1_000_000), ReplicationNodes.BeyondTheBound, stopped));
                break;
            case 2 or 3:
                // The reload waits for the callback, and so does the close.
                reads.BeginView(byName: number == 3, () => Thread.Sleep(random.Next(8))).GetAwaiter().GetResult();
                break;
            case 4:
                ReloadSchema.WriteNoteAsync(child, random.NextInt64(1_000, long.MaxValue), stopped).GetAwaiter().GetResult();
                break;
            default:
                Read(child, reads, EntryReads.Kinds.ElementAt(random.Next(EntryReads.Kinds.Count())));
                break;
        }
    }

    // A round is one write, and none comes twice. So every round that a read finds lies between those of two readings of one
    // entry, one before it and one after it; where these are the same, the read finds that round, whole. Otherwise it may find
    // entries of several rounds, and a search through ByArea may miss those that a round, which changes their indexed values,
    // moved while it ran (ILatticeIndex). A read that begins while the child loads waits for the load, and has no reading
    // before it.
    private void Read(EngineDatabase child, EntryReads reads, string kind)
    {
        long? before = child.State == LatticeDatabaseStateEnum.Ready ? RoundOfOne(reads) : null;
        var found = EntryReads.LazyKinds.Contains(kind) ? ReadByStep(reads, kind) : reads.Read(kind);
        var count = EntryReads.CountOf(kind);
        var isShort = EntryReads.IsByArea(kind) && found.Length < count;

        // Before the second reading, which a child that has closed since refuses.
        Assert.True(isShort || found.Length == count, $"The read '{kind}' found {found.Length} entries of the rounds {string.Join(' ', found.Distinct())}, not {count}.");

        if (before is { } first)
        {
            var last = RoundOfOne(reads);

            if (first == last)
            {
                EntryReads.ExpectRound(kind, first, found);
            }
            else
            {
                Assert.True(first < last && found.All(round => round >= first && round <= last),
                    $"The read '{kind}' found entries of the rounds {string.Join(' ', found.Distinct())}, between a reading of the round {first} and one of the round {last}.");
            }
        }

        if (isShort)
        {
            Interlocked.Increment(ref _shortSearches);
        }
    }

    private static long RoundOfOne(EntryReads reads) => reads.Read("get by class")[0];

    // No step of a lazy read goes on over the end of its load. The first may wait for a load, so the ends count from there on.
    // An end is told a moment after the load takes no read any more, and a step between the two is not judged here.
    // Find with options is one call, and EndOfALoadTests and ReadsOverAReloadTests hold it to the end of its load.
    private long[] ReadByStep(EntryReads reads, string kind)
    {
        using var steps = reads.Start(kind);
        var moved = steps.MoveNext();
        var endedAtFirst = Volatile.Read(ref _endedLoads);
        var found = new List<long>();
        var returned = new HashSet<long>();

        while (moved)
        {
            found.Add(EntryReads.RoundOnce(kind, returned, steps.Current));
            var ended = Volatile.Read(ref _endedLoads);
            moved = steps.MoveNext();

            if (ended != endedAtFirst)
            {
                Assert.Fail($"The read '{kind}' went on over the end of its load: it had found {found.Count} entries, and its next step {(moved ? "returned another" : "said there is no more")}. {endedAtFirst} loads had ended after its first step and {ended} before this one.");
            }
        }

        return [.. found];
    }

    private async Task WriteAsync(EngineDatabase master, CancellationToken stopped)
    {
        while (!stopped.IsCancellationRequested)
        {
            await ReloadSchema.WriteRoundAsync(master, ++_round);
            await Task.Delay(8, CancellationToken.None);
        }
    }

    private static void Add(SortedDictionary<string, int> counts, string name) => counts[name] = counts.GetValueOrDefault(name) + 1;

    private static string Told(SortedDictionary<string, int> counts) => string.Join(", ", counts.Select(count => $"{count.Value} {count.Key}"));
}
