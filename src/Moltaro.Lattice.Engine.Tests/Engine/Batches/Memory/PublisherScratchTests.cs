using System.Diagnostics;
using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.Engine.Tests.Engine.Batches.BatchSchema;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Batches.Memory;

// The publisher of a node, master or child, keeps no room of the scratch of a large batch once it has
// published it (Entities.ChangePublisher): the values a batch sets and frees in a unique index are gathered in
// scratch arrays of the publisher, which a publication that grew them past the size they are kept for lets go,
// so that the managed memory of a node does not stay at the largest batch it ever checked. A batch through a
// child moves the login of 5,000 items, each member freeing a value of the unique index ByLogin and claiming
// another. Each publisher's callback captures the scratch arrays before the position is stamped, without
// holding publication across the forwarded write's wait for its position. After the batch and a single
// write, a full collection leaves none of the four arrays alive. The arrays have no public surface.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class PublisherScratchTests
{
    private const int Members = 5_000;

    // Below the size the scratch is kept for, so that the items inserted before grow nothing to watch.
    private const int Part = 500;

    // Until the child publishes the batch of the moves, and so until the batch ends on the child, the master
    // executes the 5,000 replaces, ships a transaction of 449 KB and the child applies it. That takes 0.9 s at
    // rest and 15.8 s in the suite of the engine alone; in a loaded suite, whose process the garbage collector
    // paused for most of the time, it took more than the minute of TestWait.Bound. A publication or a batch
    // that never ends still fails the test, after this bound.
    private static readonly TimeSpan BatchBound = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task Publisher_keeps_no_scratch_of_a_large_batch_on_a_master_and_on_a_child_once_a_single_write_has_followed()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(BatchSchema.Schema);

        // The child waits beyond the bound for the application of a write it forwarded, so that the bound of
        // the test decides how long the batch may take. Its synchronization deadline, 10 s by default, counts
        // from the reply of the master to the child's publication of the position; on a machine busy with
        // other work, the child's application of the 5,000 moves took longer than that.
        await using var child = await ReplicationNodes.OpenChildAsync(ReplicationNodes.ChildWaitingBeyondTheBound(master.ListenUri!), new EngineTestInputs());

        await InsertInPartsAsync(master);
        await child.WaitForPositionAsync(master.Position).AsTask().WaitAsync(Bound);

        List<WeakReference>? masterScratch = null;
        List<WeakReference>? childScratch = null;
        master.ArmPublicationSwitch(PublicationPointEnum.BeforePosition, () => masterScratch = WatchScratch(master));
        child.ArmPublicationSwitch(PublicationPointEnum.BeforePosition, () => childScratch = WatchScratch(child));

        var started = Stopwatch.GetTimestamp();
        var commit = CommitMovesAsync(child);
        await BoundedWait.ForAsync(commit, "The forwarded batch", BatchBound, () => $"the child at {child.Position}, the master at {master.Position}");
        TestContext.Current.TestOutputHelper?.WriteLine($"The forwarded batch committed after {Stopwatch.GetElapsedTime(started)}.");
        var result = await commit;
        Assert.True(result.Changed);
        Assert.NotNull(masterScratch);
        Assert.NotNull(childScratch);
        await CheckScratchAfterAnotherWriteAsync(master, child, [.. masterScratch, .. childScratch]);
    }

    [Fact]
    public Task Forwarded_batch_reports_a_timeout_if_the_child_has_not_reached_the_position_at_the_deadline() =>
        CheckForwardedBatchDeadlineAsync(reachAtDeadline: false);

    [Fact]
    public Task Forwarded_batch_succeeds_if_the_child_reaches_the_position_at_the_deadline_with_wake_held() =>
        CheckForwardedBatchDeadlineAsync(reachAtDeadline: true);

    private static async Task CheckForwardedBatchDeadlineAsync(bool reachAtDeadline)
    {
        var deadline = TimeSpan.FromSeconds(10);
        var timerArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new ControlledTime(afterFirstTimer: timerArmed.SetResult);
        await using var master = await ReplicationNodes.OpenMasterAsync(BatchSchema.Schema, new EngineTestInputs { Time = new StillTime() });
        var childOptions = new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            Role = LatticeRoleEnum.Child,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            MasterUri = master.ListenUri!,
            SynchronizationTimeout = deadline,
        };
        await using var child = await ReplicationNodes.OpenChildAsync(childOptions, new EngineTestInputs { PositionWaitTime = time });
        await InsertInPartsAsync(master);
        await Eventually.AtAsync(child, master.Position);

        List<WeakReference>? masterScratch = null;
        master.ArmPublicationSwitch(PublicationPointEnum.BeforePosition, () => masterScratch = WatchScratch(master));
        using var childBefore = HeldPublication.Arm(child, PublicationPointEnum.BeforePosition);
        var commit = CommitMovesAsync(child);

        var started = Stopwatch.GetTimestamp();
        await childBefore.ReachedAsync(BatchBound, () => $"the child at {child.Position}, the master at {master.Position}");
        TestContext.Current.TestOutputHelper?.WriteLine($"The child's publication of the batch was reached after {Stopwatch.GetElapsedTime(started)}.");
        var childScratch = WatchScratch(child);

        await timerArmed.Task.WaitAsync(Bound);
        var committed = master.Position;
        Assert.Equal(11UL, PositionSequence.Of(committed));
        Assert.Equal(10UL, PositionSequence.Of(child.Position));
        Assert.False(childBefore.HasContinued);
        Assert.False(commit.IsCompleted);

        time.Advance(deadline);
        if (reachAtDeadline)
        {
            using var childAfter = HeldPublication.Arm(child, PublicationPointEnum.AfterPosition);
            childBefore.Release();
            await childAfter.ReachedAsync();
            Assert.Equal(committed, child.Position);
            Assert.False(commit.IsCompleted);

            time.DeliverDueTimers();
            var result = await commit.WaitAsync(Bound);
            Assert.True(result.Changed);
            Assert.Equal(committed, result.Position);
            Assert.False(childAfter.HasContinued);
        }
        else
        {
            time.DeliverDueTimers();
            var failure = await Assert.ThrowsAsync<LatticeException>(() => commit.WaitAsync(Bound));
            Assert.Equal(LatticeErrorEnum.SynchronizationTimeout, failure.Error);
            Assert.Equal(committed, failure.CommittedPosition);
            Assert.Equal(10UL, PositionSequence.Of(child.Position));
            Assert.False(childBefore.HasContinued);

            childBefore.Release();
            await child.WaitForPositionAsync(committed, Bound).AsTask().WaitAsync(Bound);
        }

        Assert.NotNull(masterScratch);
        await CheckScratchAfterAnotherWriteAsync(master, child, [.. masterScratch, .. childScratch]);
    }

    private static async Task CheckScratchAfterAnotherWriteAsync(
        EngineDatabase master, EngineDatabase child, List<WeakReference> watched)
    {
        var followUp = await child.Set<Item>().InsertAsync(Of(Members + 1, "old", group: 1)).AsTask().WaitAsync(Bound);
        await child.WaitForPositionAsync(followUp.Position).AsTask().WaitAsync(Bound);

        Assert.True(followUp.Changed);
        Assert.Equal(12UL, PositionSequence.Of(child.Position));
        Assert.Equal(4, watched.Count);
        Assert.Equal(0, Collect(watched));
        Assert.Equal($"moved {Members}", master.Set<Item>().Get((long)Members)!.Login);
        Assert.Equal($"moved {Members}", child.Set<Item>().Get((long)Members)!.Login);
    }

    // The items before the batch, in batches of Part through the master.
    private static async Task InsertInPartsAsync(EngineDatabase master)
    {
        for (var first = 1; first <= Members; first += Part)
        {
            var batch = master.CreateWriteBatch();

            for (var id = first; id < first + Part; id++)
            {
                batch.Insert(Of(id, "old", group: 1));
            }

            await batch.CommitAsync().AsTask().WaitAsync(Bound);
        }
    }

    // The batch of the moves, through the child, apart from the test, so that nothing of it stays on the
    // stack of the test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task<LatticeWriteResult> CommitMovesAsync(EngineDatabase child)
    {
        var batch = child.CreateWriteBatch();

        for (var id = 1L; id <= Members; id++)
        {
            batch.Replace(new Item { Id = id, Tag = "old", Group = 1, Login = $"moved {id}" });
        }

        return batch.CommitAsync().AsTask();
    }

    // A weak reference to every array the scratch of the values set and freed of the node's publisher holds
    // now, the largest of each holding every member of the batch being published.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference> WatchScratch(EngineDatabase node)
    {
        var publisher = node.Parts!.Publisher;
        var watched = new List<WeakReference>();

        foreach (var (name, scratch) in new (string, Array)[] { ("_claims", publisher.ClaimScratch), ("_freed", publisher.FreedScratch) })
        {
            Assert.True(scratch.Length >= Members, $"The scratch {name} of the publisher holds {scratch.Length} items, fewer than the {Members} members of the batch.");
            watched.Add(new WeakReference(scratch));
        }

        return watched;
    }

    // The arrays still alive after a full collection.
    private static int Collect(List<WeakReference> watched)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        return watched.Count(array => array.IsAlive);
    }
}
