using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Indexes;
using Moltaro.Lattice.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Lifecycle;
using Moltaro.Lattice.Engine.Tests.Engine.Protection;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.Measurements.Scenarios.Writes;
using Moltaro.Lattice.Storage;
using Moltaro.Lattice.Storage.Budgeting;
using Moltaro.Lattice.Storage.Hashing;
using Moltaro.Lattice.Storage.Roots;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.HeldInventory;
using static Moltaro.Lattice.Engine.Tests.Engine.Budgeting.InstanceBudget;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Primary;

// An insert that finds the primary index full, behind inserts that have their room reserved and are not published yet, and
// for which the budget holds the larger table and not the room of all of them in it: it is refused, and the inserts before
// it are published. The entries fall on so few chains that the overflow a new table brings, one bucket here, is too little.
public sealed class RefusedIndexGrowthTests : IDisposable
{
    private const uint OneHash = 0x5A5A_5A5A;

    // Falls into another main bucket than OneHash.
    private const uint AnotherHash = 0xA5A5_A5A5;

    // The table of the tests, full with 16 entries, and the larger one.
    private const int BucketBits = 2;
    private const int Full = IndexTable.MostEntriesPerBucket << BucketBits;

    private readonly MemoryBudget _budget = new();
    private readonly Arena _arena;
    private readonly RetiredMemory _retired;
    private readonly PrimaryIndex _index;

    public RefusedIndexGrowthTests()
    {
        _arena = new Arena(new ArenaOptions { MemoryLimit = new ArenaOptions().SegmentSize }, _budget);
        _retired = new RetiredMemory(new ReadEpochs(ReadyLifecycle.Of(new object())), _arena,
            new RootTable(new MemoryBudget(), pageLimit: null, countsLifetimes: false));
        _index = new PrimaryIndex(_retired);
    }

    public void Dispose() => _arena.Dispose();

    [Fact]
    public void Several_inserts_keep_their_room_when_a_later_one_is_refused_the_overflow_of_a_larger_table()
    {
        _index.Reserve(OneHash);
        _index.Add(OneHash, 0);
        for (var slot = 1; slot < Full; slot++)
        {
            _index.Reserve(OneHash);
        }

        ExpectRefusedAtTheOverflow(OneHash);
        for (var slot = 1u; slot < Full; slot++)
        {
            _index.Add(OneHash, slot);
        }

        ExpectReservedWithMemory(OneHash, Full);
        Assert.Equal(Enumerable.Range(0, Full + 1), Found(OneHash));
    }

    // The one insert found an empty word in its chain, so it has no overflow bucket reserved. In a larger table the entries
    // of its chain lie closer and leave none, and those of the other chain take the one bucket.
    [Fact]
    public void One_insert_that_counts_on_an_empty_word_keeps_it_when_a_later_one_is_refused_the_overflow_of_a_larger_table()
    {
        for (var slot = 0u; slot < Full; slot++)
        {
            var hash = slot < Full / 2 ? OneHash : AnotherHash;
            _index.Reserve(hash);
            _index.Add(hash, slot);
        }

        var table = _index.TableAndVersion(out _);
        Assert.NotEqual(table.BucketOf(OneHash), table.BucketOf(AnotherHash));
        _index.Remove(OneHash, 0);
        var bytes = _index.Bytes;
        _index.Reserve(OneHash);
        Assert.Equal(bytes, _index.Bytes);

        ExpectRefusedAtTheOverflow(AnotherHash);
        _index.Add(OneHash, 0);
        ExpectReservedWithMemory(AnotherHash, Full);
        Assert.Equal(Enumerable.Range(0, Full / 2), Found(OneHash));
        Assert.Equal(Enumerable.Range(Full / 2, (Full / 2) + 1), Found(AnotherHash));
    }

    // Also where the budget still holds a part of the overflow.
    [Fact]
    public void The_index_stays_as_it_was_at_whatever_byte_its_growth_is_refused()
    {
        _index.Reserve(OneHash);
        _index.Add(OneHash, 0);
        for (var slot = 1; slot < Full; slot++)
        {
            _index.Reserve(OneHash);
        }

        _retired.Drain();
        var before = State();
        var refused = 0;
        for (var room = 0L; ; room += 8)
        {
            _budget.Open(before.Charged + room);
            try
            {
                _index.Reserve(OneHash);
                break;
            }
            catch (BudgetRefusedException)
            {
                refused++;
            }

            // The room for arrays that wait for the reads goes with the next look.
            _budget.Open(long.MaxValue);
            _retired.Drain();
            Assert.Equal(before, State());
        }

        Assert.True(8L * refused > IndexTable.LeastCapacity(BucketBits + 1), $"The growth was refused only {refused} times.");
        for (var slot = 1u; slot <= Full; slot++)
        {
            _index.Add(OneHash, slot);
        }

        Assert.Equal(Enumerable.Range(0, Full + 1), Found(OneHash));
    }

    [Fact]
    public void A_larger_table_has_the_room_of_every_insert_when_it_is_published()
    {
        for (var slot = 0; slot < Full; slot++)
        {
            _index.Reserve(OneHash);
        }

        var published = (Bytes: 0L, Replacement: 0L);
        _index.ArmGrowthSwitch(() => published = (_index.Bytes, _index.ReplacementBytes));
        _index.Reserve(OneHash);
        Assert.Equal((_index.Bytes, _index.Bytes), published);
    }

    [Fact]
    public async Task Inserts_in_the_persistence_step_are_published_when_a_later_one_is_refused_the_overflow_of_a_larger_table()
    {
        var storage = new HeldPersistence(holding: false);
        await using var database = await OpenAsync(4L * Segment, new CountingNativeAllocator(), schema: ClashSchema.Schema, persistence: storage);
        var clashes = database.Set<ClashSchema.Clash>();
        var keys = CollidingKeys.Of(Full + 1);
        await clashes.InsertAsync(ClashSchema.Of(keys[0]));
        storage.Hold();
        using var batch = database.CreateWriteBatch();
        foreach (var key in keys[1..Full])
        {
            batch.Insert(ClashSchema.Of(key));
        }

        var group = batch.CommitAsync().AsTask();
        await storage.NextAsync();
        database.DrainRetired();

        // A table a growth retires stays with the read, so the write that waits finds no more memory than at its first try.
        // Its caller gives it up then, since what the group gives back can be enough for it.
        using var read = await HeldRead.StartAsync(database, () => clashes.Get(keys[0])?.Id);
        using (LeaveAbout(database, UnitEstimate(1) + TableBytes(BucketBits + 1), out _))
        {
            using var caller = new CancellationTokenSource();
            var waits = RefusedWriteWait.Begins(database);
            var later = clashes.InsertAsync(ClashSchema.Of(keys[Full]), caller.Token).AsTask();
            await RefusedWriteWait.ExpectWaitingAsync(waits, later);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => later.WaitAsync(Bound));
            storage.ReleaseAll();
            await group.WaitAsync(Bound);
            await read.ReleaseAsync();
        }

        await clashes.InsertAsync(ClashSchema.Of(keys[Full])).AsTask().WaitAsync(Bound);
        Assert.Equal(LatticeDatabaseStateEnum.Ready, database.State);
        Assert.All(keys, key => Assert.Equal(key, clashes.Get(key)?.Number));
    }

    // The budget holds the arrays of the larger table to the byte: they are charged, and the refusal comes after them.
    private void ExpectRefusedAtTheOverflow(uint hash)
    {
        _retired.Drain();
        var before = State();
        Assert.Equal(BucketBits, before.Table.BucketBits);
        var larger = IndexTable.LeastCapacity(BucketBits + 1);
        _budget.Open(before.Charged + larger);
        _budget.ResetPeak();
        Assert.Throws<BudgetRefusedException>(() => _index.Reserve(hash));
        Assert.Equal(before.Charged + larger, _budget.Peak);
        Assert.Equal(before, State());
    }

    private void ExpectReservedWithMemory(uint hash, uint slot)
    {
        _budget.Open(long.MaxValue);
        _index.Reserve(hash);
        _index.Add(hash, slot);
        Assert.Equal(BucketBits + 1, _index.TableAndVersion(out _).BucketBits);
        Assert.Equal(0, _retired.ReservedPlaces);
    }

    private (IndexTable Table, int Version, long Bytes, long Replacement, int Places, long Charged) State()
    {
        var table = _index.TableAndVersion(out var version);
        return (table, version, _index.Bytes, _index.ReplacementBytes, _retired.ReservedPlaces, _budget.Charged);
    }

    private IEnumerable<int> Found(uint hash)
    {
        var found = new List<int>();
        var probe = _index.Find(hash);
        while (probe.Next(out var slot))
        {
            found.Add((int)slot);
        }

        return found.Order();
    }
}
