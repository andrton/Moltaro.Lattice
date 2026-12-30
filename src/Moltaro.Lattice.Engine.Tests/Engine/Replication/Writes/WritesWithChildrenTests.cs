using System.Collections.Concurrent;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Delivery;
using Moltaro.Lattice.Replication;
using Moltaro.Lattice.TestSupport.Positions;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Writes;

// A master of the engine accepts writes while children are connected or loading, and no write is refused
// because of a child (docs/design/milestone-1-engine-contract.md, "Replication transport and initial
// loading"):
// - while a child is connected, every write is published, also a delete of an absent key, which takes a
//   position of its own, and the child applies each of them;
// - while a child is loading, held in the middle of its load by a link (HeldLink), a write is published,
//   and the child that completes its load has it;
// - writes of several callers that race the registration of a child — the start of its capture, S, taken
//   in a hold of the lock of the writes — are all published, and the child ends with every one of them:
//   a write published before S is in what the child copies, one published after S in the tail it is
//   sent, and none falls between the two.
// What a master holds for a child that has gone is stated by the tests of Delivery.
public sealed class WritesWithChildrenTests
{
    private const int Writers = 4;

    [Fact]
    public async Task Master_publishes_every_write_while_a_child_is_connected_and_the_child_applies_each()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertAsync(master, 1, 2, dataBytes: 16);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var readiness = child.Position;
        var pieces = master.Set<PieceSchema.Piece>();
        var records = master.Set("Piece");

        var inserted = await pieces.InsertAsync(PieceSchema.Of(3, name: 8));
        var deleted = await records.DeleteAsync(1L);
        var deletedNothing = await records.DeleteAsync(404L);

        Assert.True(deleted.Changed);
        Assert.False(deletedNothing.Changed);
        Assert.Equal(PositionSequence.Of(readiness) + 1, PositionSequence.Of(inserted.Position));
        Assert.Equal(PositionSequence.Of(readiness) + 2, PositionSequence.Of(deleted.Position));
        Assert.Equal(PositionSequence.Of(readiness) + 3, PositionSequence.Of(deletedNothing.Position));

        await Eventually.AtAsync(child, master.Position);
        Pieces.ExpectSameAt(master, child);
        Assert.Null(child.Set<PieceSchema.Piece>().Get(1L));
        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(3L));
    }

    [Fact]
    public async Task Master_publishes_a_write_while_a_child_is_loading_and_the_child_has_it_once_ready()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema);
        await Pieces.InsertBeyondALinkAsync(master);
        var before = master.Position;
        await using var link = HeldLink.Start(master.ListenUri!);
        await using var child = (EngineDatabase)LatticeDatabase.Create(ReplicationNodes.ChildOptions(link.Address, ReplicationNodes.BeyondTheBound));

        var opening = child.OpenAsync().AsTask();
        await link.HeldAsync();
        await MasterAndChild.EventuallyAsync(() => child.State == LatticeDatabaseStateEnum.Loading);

        var written = await master.Set<PieceSchema.Piece>().InsertAsync(PieceSchema.Of(100, name: 8)).AsTask().WaitAsync(Bound);
        Assert.NotEqual(before, written.Position);

        link.Release();
        await opening.WaitAsync(Bound);

        Assert.NotNull(child.Set<PieceSchema.Piece>().Get(100L));
        Pieces.ExpectSameAt(master, child);
    }

    [Fact]
    public async Task Writes_that_race_the_registration_of_a_child_are_all_published_and_all_reach_the_child()
    {
        const int burst = 4096;
        var held = new HeldMasterSend(FrameKindEnum.HelloReply);
        // Registration must overlap the writers. Holding the hello reply
        // prevents acknowledgement of the entire burst. Elapsed delivery
        // time is controlled independently in the delivery deadline tests.
        await using var master = await ReplicationNodes.OpenMasterAsync(PieceSchema.Schema,
            new EngineTestInputs { BeforeMasterSend = held.WaitAsync, Time = new StillTime() });
        var childOptions = ReplicationNodes.ChildOptions(master.ListenUri!, ReplicationNodes.BeyondTheBound);
        await using var child = EngineDatabase.Create(childOptions, new EngineTestInputs { Time = new StillTime() });
        var published = new ConcurrentBag<long>();
        var started = Enumerable.Range(0, Writers).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        // Four writers race registration on their own threads. Even if none of their writes
        // is acknowledged before readiness, the whole burst fits in the default delivery limit.
        Task[] StartWriters(int first, int count) => Enumerable.Range(0, Writers)
            .Select(writer => OwnThread.Run(() =>
            {
                var pieces = master.Set<PieceSchema.Piece>();

                for (var attempt = first; attempt < first + count; attempt++)
                {
                    var id = (writer * 1_000_000_000L) + attempt;
                    OwnThread.Wait(pieces.InsertAsync(PieceSchema.Of(id, name: 8)));
                    published.Add(id);

                    if (attempt == 0)
                    {
                        started[writer].TrySetResult();
                    }
                }
            }))
            .ToArray();

        Task opening;
        using (held)
        {
            var writers = StartWriters(0, burst);
            try
            {
                // Start opening as soon as every writer has inserted once or failed.
                await Task.WhenAll(writers.Select((running, index) => Task.WhenAny(running, started[index].Task))).WaitAsync(Bound);
                opening = child.OpenAsync().AsTask();
            }
            finally
            {
                await Task.WhenAll(writers).WaitAsync(Bound);
            }

            // Registration precedes the hello reply. Even if the burst finished before
            // registration, each writer now publishes into the tail before the child is ready.
            var completed = await Task.WhenAny(opening, held.EnteredAsync());
            await completed;
            if (completed == opening)
            {
                Assert.Fail("The child became ready before the master sent its hello reply.");
            }

            await Task.WhenAll(StartWriters(burst, 1)).WaitAsync(Bound);
        }

        await opening.WaitAsync(Bound);
        await Task.WhenAll(StartWriters(burst + 1, 1)).WaitAsync(Bound);

        await Eventually.AtAsync(child, master.Position);

        var onMaster = master.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).ToHashSet();
        var onChild = child.Set<PieceSchema.Piece>().Enumerate().Select(piece => piece.Id).ToHashSet();

        Assert.True(onMaster.SetEquals(published), "The master does not hold exactly the writes that were published.");
        Assert.True(onChild.SetEquals(published), "The child does not hold exactly the writes that were published.");
        Pieces.ExpectSameAt(master, child);
    }
}
