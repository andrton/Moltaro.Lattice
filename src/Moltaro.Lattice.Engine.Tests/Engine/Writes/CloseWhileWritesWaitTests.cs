using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.TestSupport.Positions;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Writes;

// A close waits for the writes admitted before it and for a persistence step in progress, and frees the
// arena only then (exception X6). The persistence step of the test
// (HeldPersistence) holds a replace of entity 1 while a replace of entity 1 waits behind it in the
// chain of its entity and an insert of entity 2 is prepared and waits in the queue. A close then does
// not complete, and a write made after it is ObjectDisposedException. Once the persistence step completes,
// every write admitted before the close is published, the close completes, and every piece of native
// memory the database obtained was returned (CountingNativeAllocator). A close while a write is
// resolved for memory and later writes are held back is stated by RefusalResolutionTests. Every wait
// is bounded.
public sealed class CloseWhileWritesWaitTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_refused_notification_preserves_both_writes_of_a_group_and_lets_close_finish(bool failCommit, bool enqueue)
    {
        var storage = new HeldPersistence();
        var database = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs { Persistence = storage });
        var pieces = database.Set<PieceSchema.Piece>();
        var context = new RefusingContext(enqueue);
        var callbacks = 0;
        Task? closing = null;

        try
        {
            // Hold the first write so the next two reach persistence in one group.
            var first = pieces.InsertAsync(PieceSchema.Of(1, name: 10)).AsTask();
            var held = await storage.NextAsync();
            var sibling = pieces.InsertAsync(PieceSchema.Of(2, name: 10));
            var caller = pieces.InsertAsync(PieceSchema.Of(3, name: 10));
            held.Release();
            var group = await storage.NextAsync();

            Assert.True((await first.WaitAsync(Bound)).Changed);
            Assert.Equal(2, group.Count);
            Assert.False(sibling.IsCompleted);
            Assert.False(caller.IsCompleted);

            // Register and consume separately so even a dispatcher that drops the
            // notification cannot prevent the test from observing the write's outcome.
            context.Run(() => caller.GetAwaiter().OnCompleted(() => Interlocked.Increment(ref callbacks)));
            closing = database.CloseAsync().AsTask();
            Assert.False(closing.IsCompleted);

            if (failCommit)
            {
                group.Fail(new IOException("The persistence step failed."));
            }
            else
            {
                group.Release();
            }

            await closing.WaitAsync(Bound);
            Assert.Equal(LatticeDatabaseStateEnum.Closed, database.State);
            Assert.True(caller.IsCompleted);
            Assert.True(sibling.IsCompleted);
            Assert.Equal(1, context.Posts);
            Assert.Equal(0, callbacks);
            context.Drain();
            Assert.Equal(enqueue ? 1 : 0, callbacks);

            if (failCommit)
            {
                var failure = await Assert.ThrowsAsync<LatticeException>(() => caller.AsTask());
                var other = await Assert.ThrowsAsync<LatticeException>(() => sibling.AsTask());
                Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, failure.Error);
                Assert.Equal(LatticeErrorEnum.IndeterminateOutcome, other.Error);
            }
            else
            {
                var result = await caller;
                var other = await sibling;
                Assert.True(result.Changed);
                Assert.True(other.Changed);
                Assert.Equal(3UL, PositionSequence.Of(result.Position));
                Assert.Equal(2UL, PositionSequence.Of(other.Position));
            }
        }
        finally
        {
            storage.ReleaseAll();
            if (closing is null)
            {
                await database.CloseAsync().AsTask().WaitAsync(Bound);
            }
        }
    }

    [Fact]
    public async Task Close_while_a_group_is_held_in_the_persistence_step_and_writes_wait_completes_once_every_write_is_published()
    {
        var allocator = new CountingNativeAllocator();
        var storage = new HeldPersistence(holding: false);
        var database = await EngineMaster.OpenAsync(PieceSchema.Schema, new EngineTestInputs
        {
            Arena = new ArenaOptions { MemoryLimit = 64L * new ArenaOptions().SegmentSize },
            Allocator = allocator,
            Persistence = storage,
        });
        var pieces = database.Set<PieceSchema.Piece>();
        Task? closing = null;

        try
        {
            await pieces.InsertAsync(PieceSchema.Of(1, name: 10));
            storage.Hold();

            var held = PieceSchema.Of(1, name: 26);
            var heldWrite = pieces.ReplaceAsync(held).AsTask();
            await storage.NextAsync();

            var chained = PieceSchema.Of(1, name: 42);
            var chainedWrite = pieces.ReplaceAsync(chained).AsTask();
            var queued = PieceSchema.Of(2, name: 10, note: 300);
            var queuedWrite = pieces.InsertAsync(queued).AsTask();

            await CountersWait.PreparedAsync(database, PieceTally.SlotBytesOf(held) + PieceTally.SlotBytesOf(queued));

            closing = database.CloseAsync().AsTask();
            Task<LatticeWriteResult>[] waiting = [heldWrite, chainedWrite, queuedWrite];

            Assert.False(closing.IsCompleted, "The close completed while a group was held in the storage step.");
            Assert.DoesNotContain(waiting, write => write.IsCompleted);
            Assert.True(allocator.Outstanding > 0, "The native memory was returned while writes were in progress.");
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pieces.InsertAsync(PieceSchema.Of(3, name: 10)).AsTask().WaitAsync(Bound));

            storage.ReleaseAll();

            var results = await Task.WhenAll(waiting).WaitAsync(Bound);

            Assert.All(results, result => Assert.True(result.Changed));

            await closing.WaitAsync(Bound);

            Assert.Equal(LatticeDatabaseStateEnum.Closed, database.State);
            Assert.Equal(0, allocator.Outstanding);
            Assert.Equal(allocator.Obtained, allocator.Returned);
        }
        finally
        {
            storage.ReleaseAll();
            await (closing ?? database.CloseAsync().AsTask()).WaitAsync(Bound);
        }
    }
}
