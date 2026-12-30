using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Primary;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Persistence.Failures.NotConfirming;

// A told group is settled with what it took before it was sent: the memory may have run full while the standby was away.
public sealed class SettledInFullMemoryTests
{
    // Stored out of line.
    private const int DataLength = 100_000;

    // The main buckets of the index full with this many entries, as a power of two.
    private const int BucketBits = 2;
    private const int Full = 16;

    private readonly StoreWithStandby _store = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_told_batch_that_is_in_the_store_is_published_whole_when_no_other_write_has_memory(bool throughAChild)
    {
        await using var master = await _store.OpenAsync(UniqueSchema.Schema, listens: true, fourSegments: true);
        await using var child = await _store.OpenChildAsync(master);
        var accounts = master.Set<UniqueSchema.Account>();
        var stored = await StoreThreeAsync(accounts);
        await child.WaitForPositionAsync(stored, Bound).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        using var batch = OneOfEach(throughAChild ? child : master);
        var id = await _store.TellAsync(master, batch.CommitAsync().AsTask());

        using (LeaveAbout(master, UnitEstimate(1) - 8, out _))
        {
            await RefuseForTheStoreAsync(master, () => accounts.InsertAsync(UniqueSchema.Of(5, "eve")));
            await SettleAsync(master);
            await child.WaitForPositionAsync(master.Position, Bound).AsTask().WaitAsync(Bound);
            foreach (var node in new[] { master, child })
            {
                var seen = node.Set<UniqueSchema.Account>();
                Assert.Equal("ann", seen.Get(1L)?.Login);
                Assert.Equal(DataLength, seen.Get(2L)?.Data?.Length);
                Assert.Null(seen.Get(3L));
                Assert.Equal([4L], UniqueSchema.OwnersOf(seen, "dan"));
                Assert.Equal([2L], UniqueSchema.OwnersOf(seen, "bill"));
                Assert.Empty(UniqueSchema.OwnersOf(seen, "bob"));
                Assert.Empty(UniqueSchema.OwnersOf(seen, "cid"));
            }
        }

        Assert.Equal(1, _store.Sends(id));
        Assert.Equal(5UL, (await accounts.InsertAsync(UniqueSchema.Of(5, "eve")).AsTask().WaitAsync(Bound)).Position.Sequence);
    }

    [Fact]
    public async Task A_told_batch_that_is_not_in_the_store_is_given_back_when_no_other_write_has_memory()
    {
        await using var master = await _store.OpenAsync(UniqueSchema.Schema, fourSegments: true);
        var accounts = master.Set<UniqueSchema.Account>();
        await StoreThreeAsync(accounts);
        _store.LoseStandby(reaches: false);
        using var batch = OneOfEach(master);
        await _store.TellAsync(master, batch.CommitAsync().AsTask());

        using (LeaveAbout(master, UnitEstimate(1) - 8, out _))
        {
            await RefuseForTheStoreAsync(master, () => accounts.InsertAsync(UniqueSchema.Of(5, "eve")));
            await SettleAsync(master);
            Assert.Equal(["ann", "bob", "cid", null], Enumerable.Range(1, 4).Select(key => accounts.Get((long)key)?.Login));
            Assert.Empty(UniqueSchema.OwnersOf(accounts, "dan"));
        }

        using var again = OneOfEach(master);
        Assert.Equal(4UL, (await again.CommitAsync().AsTask().WaitAsync(Bound)).Position.Sequence);
        Assert.Equal([4L], UniqueSchema.OwnersOf(accounts, "dan"));
    }

    // The keys share one chain of the index, for which a larger table has too little overflow of its own.
    [Fact]
    public async Task Told_inserts_that_are_in_the_store_are_published_when_a_later_one_was_refused_the_overflow_of_a_larger_index()
    {
        await using var master = await _store.OpenAsync(fourSegments: true, indexSeed: 0);
        var pieces = master.Set<PieceSchema.Piece>();
        var keys = CollidingKeys.Of(Full + 1);
        await pieces.InsertAsync(PieceSchema.Of(keys[0], 4)).AsTask().WaitAsync(Bound);
        _store.LoseStandby();
        await TellInsertsAsync(master, keys[1..Full]);
        using (var read = await HeldRead.StartAsync(master, () => pieces.Get(keys[0])?.Id))
        using (LeaveTheLargerTable(master))
        {
            await RefuseForTheStoreAsync(master, () => pieces.InsertAsync(PieceSchema.Of(keys[Full], 4)));
            await SettleAsync(master);
            Assert.All(keys[..Full], key => Assert.Equal(key, pieces.Get(key)?.Id));
            await read.ReleaseAsync();
        }

        Assert.Equal(3UL, (await pieces.InsertAsync(PieceSchema.Of(keys[Full], 4)).AsTask().WaitAsync(Bound)).Position.Sequence);
        Assert.Equal(keys.Order(), pieces.Enumerate().Select(piece => piece.Id).Order());
    }

    // The first group makes the structures as large as the second needs them.
    [Fact]
    public async Task Told_inserts_that_are_not_in_the_store_leave_nothing_charged_when_a_later_one_was_refused_the_overflow_of_a_larger_index()
    {
        await using var master = await _store.OpenAsync(fourSegments: true, indexSeed: 0);
        var pieces = master.Set<PieceSchema.Piece>();
        var keys = CollidingKeys.Of(Full + 1);
        await pieces.InsertAsync(PieceSchema.Of(keys[0], 4)).AsTask().WaitAsync(Bound);
        _store.LoseStandby(reaches: false);
        await TellInsertsAsync(master, keys[1..Full]);
        await SettleAsync(master);
        var charged = await ChargedAtRestAsync(pieces, absent: keys[Full]);

        _store.LoseStandby(reaches: false);
        await TellInsertsAsync(master, keys[1..Full]);
        using (var read = await HeldRead.StartAsync(master, () => pieces.Get(keys[0])?.Id))
        using (LeaveTheLargerTable(master))
        {
            await RefuseForTheStoreAsync(master, () => pieces.InsertAsync(PieceSchema.Of(keys[Full], 4)));
            await SettleAsync(master);
            await read.ReleaseAsync();
        }

        Assert.Equal(charged, await ChargedAtRestAsync(pieces, absent: keys[Full]));
        Assert.Equal([keys[0]], pieces.Enumerate().Select(piece => piece.Id));
        Assert.True((await pieces.InsertAsync(PieceSchema.Of(keys[Full], 4)).AsTask().WaitAsync(Bound)).Changed);

        // A told group lets go of its inputs before the next write is sent, here one that changes nothing.
        async Task<long> ChargedAtRestAsync(ILatticeSet<PieceSchema.Piece> set, long absent)
        {
            Assert.False((await set.DeleteAsync(absent).AsTask().WaitAsync(Bound)).Changed);
            master.DrainRetired();
            return master.Budget.Charged;
        }
    }

    private static async Task<LatticePosition> StoreThreeAsync(ILatticeSet<UniqueSchema.Account> accounts)
    {
        await accounts.InsertAsync(UniqueSchema.Of(1, "ann")).AsTask().WaitAsync(Bound);
        await accounts.InsertAsync(UniqueSchema.Of(2, "bob")).AsTask().WaitAsync(Bound);
        return (await accounts.InsertAsync(UniqueSchema.Of(3, "cid")).AsTask().WaitAsync(Bound)).Position;
    }

    private static ILatticeWriteBatch OneOfEach(EngineDatabase node)
    {
        var batch = node.CreateWriteBatch();
        batch.Insert(UniqueSchema.Of(4, "dan"));
        batch.Replace(UniqueSchema.Of(2, "bill", data: DataLength));
        batch.Delete("Account", 3L);
        return batch;
    }

    private async Task TellInsertsAsync(EngineDatabase master, long[] keys)
    {
        using var batch = master.CreateWriteBatch();
        foreach (var key in keys)
        {
            batch.Insert(PieceSchema.Of(key, 4));
        }

        await _store.TellAsync(master, batch.CommitAsync().AsTask());
    }

    // Room for one insert and the arrays of the larger table, and none for more overflow in it. The read a test holds keeps
    // every table a growth retires, so the write that waits finds no more memory than at its first try.
    private static IDisposable LeaveTheLargerTable(EngineDatabase master)
    {
        master.DrainRetired();
        return LeaveAbout(master, UnitEstimate(1) + TableBytes(BucketBits + 1), out _);
    }

    // The write waits for memory until the window ends, and the clock then stands at the beginning of the next one.
    private async Task RefuseForTheStoreAsync(EngineDatabase master, Func<ValueTask<LatticeWriteResult>> insert)
    {
        var waits = RefusedWriteWait.Begins(master);
        var write = insert().AsTask();
        var id = _store.LastId;
        await RefusedWriteWait.ExpectWaitingAsync(waits, write);
        await _store.DriveToFailureAsync(write, LatticeErrorEnum.Unavailable, id);
    }

    private async Task SettleAsync(EngineDatabase master)
    {
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
        _store.ReturnStandby();
        await _store.DriveAsync(() => master.GetLocalStatus() is { State: not LatticeDatabaseStateEnum.Ready } or { QueuedWrites: 0 },
            "The told group was not settled.");
        Assert.Equal(LatticeDatabaseStateEnum.Ready, master.State);
    }
}
