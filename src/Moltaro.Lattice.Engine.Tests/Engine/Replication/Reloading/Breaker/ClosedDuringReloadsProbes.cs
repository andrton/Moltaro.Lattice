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
            ListenUri = MasterAndChild.Loopback,
            PendingDeliveryByteLimit = KeptForAChild,
            SlowPeerTimeout = stops ? ShortTimeout : new LatticeDatabaseOptions().SlowPeerTimeout,
        }, new EngineTestInputs());
        await ReloadSchema.WriteRoundAsync(master, 1);
        var states = new SortedDictionary<string, int>();
        var steps = new SortedDictionary<string, int>();
        try
        {
            for (var seed = FirstSeed; seed < FirstSeed + Rounds; seed++)
            {
                await CloseAsync(master, seed, stops, states, steps);
            }
        }
        finally
        {
            output.WriteLine($"Closed in {Told(states)}, after {Told(steps)}.");
        }

        await Returning.MasterServesAsync(master, 0);
        Assert.True(Rounds < 10 || steps.Count > 1, "Every close met the same step of a reload.");
    }

    private static async Task CloseAsync(EngineDatabase master, int seed, bool stops, SortedDictionary<string, int> states, SortedDictionary<string, int> steps)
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
                begins.TrySetResult();
                pause?.Reach(step);
            },
            BeforeChildPreparationMember = _ => pause?.Step(),
            BeforeChildSendAdmission = _ => pause?.Step(),
            BeforeChildFollowing = pause is null ? null : pause.BeforeFollowing,
        });
        link.Fail();
        using var stopped = new CancellationTokenSource();
        var writing = WriteAsync(master, stopped.Token);
        var reads = new EntryReads(child);
        var begun = Enumerable.Range(0, 14).Select(number => OwnThread.Run(() => OperateAsync(child, reads, new Random(HashCode.Combine(seed, number)), number))).ToArray();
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

        await BoundedWait.ForAsync(Task.WhenAll(closing), $"Seed {seed}: the close of a child in {child.State} after {last}", CloseBound);
        await BoundedWait.ForAsync(Task.WhenAll(begun), $"Seed {seed}: what the closed child had begun", CloseBound);
        await stopped.CancelAsync();
        await writing;
        Assert.True(child.FollowingTask is null or { IsCompleted: true }, $"Seed {seed}: the closed child follows its master.");
        Assert.Equal(LatticeDatabaseStateEnum.Closed, child.State);
        memory.ExpectEverythingReturned();
        Assert.Equal(0, child.Budget.Charged);
    }

    // Goes on until the child is closed, over everything it is refused meanwhile. A read finds one load.
    private static async Task OperateAsync(EngineDatabase child, EntryReads reads, Random random, int number)
    {
        while (true)
        {
            try
            {
                await OperateOnceAsync(child, reads, random, number);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (LatticeException exception) when (exception.Error is LatticeErrorEnum.Unavailable or LatticeErrorEnum.IndeterminateOutcome)
            {
                // Its load has ended, or the child has lost its master or closes.
                await Task.Delay(1);
            }
        }
    }

    private static async Task OperateOnceAsync(EngineDatabase child, EntryReads reads, Random random, int number)
    {
        switch (number)
        {
            case 0:
                await child.Locks.AcquireExclusiveAsync("one for all");
                break;
            case 1:
                await child.WaitForPositionAsync(Returning.Ahead(child.Position, 1_000_000), ReplicationNodes.BeyondTheBound);
                break;
            case 2 or 3:
                // The reload waits for the callback, and so does the close.
                await reads.BeginView(byName: number == 3, () => Thread.Sleep(random.Next(8)));
                break;
            case 4:
                await ReloadSchema.WriteNoteAsync(child, random.NextInt64(1_000, long.MaxValue));
                break;
            default:
                var kind = EntryReads.Kinds.ElementAt(random.Next(EntryReads.Kinds.Count()));
                EntryReads.OneRound(kind, reads.Read(kind));
                break;
        }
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
