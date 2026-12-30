using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Forwarding;
using Moltaro.Lattice.Engine.Tests.Replication;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Persistence;
using Moltaro.Lattice.TestSupport.Replication;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Locks.LockWire;
using static Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting.Returning;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Replication.Reconnecting;

// A child that is back does everything it did before: nothing that ends with a connection stays ended on the child.
public sealed class RequestsAfterAReturnTests
{
    // The generation of the operation IDs the child had is one its master admits, or one that closed during the loss.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_kind_of_request_works_on_a_child_that_is_back(bool generationClosed)
    {
        var operations = new ControlledTime();
        await using var master = await OpenMasterAsync(new EngineTestInputs { OperationTime = operations });
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link, ReturningByItself());
        var pieces = child.Set<PieceSchema.Piece>();
        var early = await InsertAsync(child, 2).WaitAsync(Bound);

        link.Cut(refusing: true);
        await MasterServesAsync(master, 0);
        if (generationClosed)
        {
            operations.Advance(3 * WriteCoordinator.GenerationDuration);
        }

        link.Refusing = false;
        await ResumedAsync(child, link);

        Assert.True((await InsertAsync(child, 3).WaitAsync(Bound)).Changed);
        Assert.True((await pieces.ReplaceAsync(PieceSchema.Of(3, 20)).AsTask().WaitAsync(Bound)).Changed);
        Assert.True((await pieces.UpsertAsync(PieceSchema.Of(4, 8)).AsTask().WaitAsync(Bound)).Changed);
        Assert.True((await pieces.DeleteAsync(1L).AsTask().WaitAsync(Bound)).Changed);
        var batch = child.CreateWriteBatch();
        batch.Insert(PieceSchema.Of(5, 8));
        batch.Replace(PieceSchema.Of(4, 30));
        var last = await batch.CommitAsync().AsTask().WaitAsync(Bound);
        Assert.Equal(master.Position, last.Position);
        Assert.Equal([2, 3, 4, 5], KeysOf(child));
        Assert.Equal((20, 30), (pieces.Get(3L)!.Name.Length, pieces.Get(4L)!.Name.Length));

        Assert.Equal(early, (await child.GetOperationStatusAsync(early.OperationId).AsTask().WaitAsync(Bound)).Result);
        Assert.Equal(early, await pieces.InsertAsync(PieceSchema.Of(2, 8), early.OperationId).AsTask().WaitAsync(Bound));
        await using (await child.Locks.AcquireExclusiveAsync(Team).AsTask().WaitAsync(Bound))
        {
            Assert.Null(await master.Locks.TryAcquireSharedAsync(Team));
        }

        await using var shared = await master.Locks.TryAcquireExclusiveAsync(Team);
        Assert.NotNull(shared);
    }

    // The child keeps room for one delete that needs no other memory (Forwarding.Memory.ChildDeleteTests).
    [Fact]
    public async Task A_delete_on_a_child_that_is_back_and_whose_memory_is_full_is_forwarded_and_commits()
    {
        Action? atRequest = null;
        await using var master = await OpenMasterAsync(new EngineTestInputs { ObserveMasterRequestFrame = _ => Interlocked.Exchange(ref atRequest, null)?.Invoke() });
        await InsertAsync(master, 1);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, memoryLimit: ForwardingNodes.Limit), new EngineTestInputs());
        link.Cut();
        await ResumedAsync(child, link);

        using var full = LeaveAbout(child, 0, out _);
        Volatile.Write(ref atRequest, full.Dispose);
        var deleted = await child.Set<PieceSchema.Piece>().DeleteAsync(1L).AsTask().WaitAsync(Bound);

        Assert.True(deleted.Changed);
        Assert.Empty(KeysOf(child));
    }

    // The master holds the request of the first delete, and with it the room of the child for one delete. The second arms
    // the end of its time when it begins to wait for that room.
    [Fact]
    public async Task A_delete_on_a_child_that_is_back_waits_until_another_one_gives_up_the_room_both_need()
    {
        using var taking = new HeldEngineCallback();
        var delivery = new ControlledTime();
        await using var master = await OpenMasterAsync(new EngineTestInputs { Time = new StillTime(), ObserveMasterRequestFrame = _ => taking.Hold() });
        await InsertAsync(master, 1);
        await InsertAsync(master, 2);
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await ReplicationNodes.OpenChildAsync(ChildOptions(link.Address, memoryLimit: ForwardingNodes.Limit),
            new EngineTestInputs { DeliveryTime = delivery });
        var pieces = child.Set<PieceSchema.Piece>();
        link.Cut();
        await ResumedAsync(child, link);

        using var full = LeaveAbout(child, 0, out _);
        var first = pieces.DeleteAsync(1L).AsTask();
        await taking.ReachedAsync(first);
        var timers = delivery.LiveTimers;
        var second = pieces.DeleteAsync(2L).AsTask();
        Assert.Equal(timers + 1, delivery.LiveTimers);
        Assert.False(second.IsCompleted, "The delete did not wait for the room the other one holds.");

        full.Dispose();
        taking.Release();
        Assert.True((await first.WaitAsync(Bound)).Changed);
        Assert.True((await second.WaitAsync(Bound)).Changed);
        Assert.Empty(KeysOf(child));
    }

    // One change reaches the child while it catches up, and one after it.
    [Fact]
    public async Task An_index_of_a_child_that_is_back_finds_what_changed_during_the_loss_and_after_it_and_nothing_it_replaced()
    {
        await using var master = await ReplicationNodes.OpenMasterAsync(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = UniqueSchema.Schema,
            ListenUri = LoopbackAddresses.NextListenUri(),
        }, new EngineTestInputs());
        var accounts = master.Set<UniqueSchema.Account>();
        await accounts.InsertAsync(UniqueSchema.Of(1, "first"));
        await accounts.InsertAsync(UniqueSchema.Of(2, "second"));
        await using var link = ReturningLink.Start(master.ListenUri!);
        await using var child = await OpenChildAsync(link);

        link.Cut(refusing: true);
        await accounts.ReplaceAsync(UniqueSchema.Of(1, "during"));
        link.Refusing = false;
        await ResumedAsync(child, link);
        await Eventually.AtAsync(child, (await accounts.ReplaceAsync(UniqueSchema.Of(2, "after"))).Position);

        foreach (var (login, owners) in new (string, long[])[] { ("first", []), ("second", []), ("during", [1]), ("after", [2]) })
        {
            Assert.Equal(owners, UniqueSchema.OwnersOf(child.Set<UniqueSchema.Account>(), login));
        }
    }
}
