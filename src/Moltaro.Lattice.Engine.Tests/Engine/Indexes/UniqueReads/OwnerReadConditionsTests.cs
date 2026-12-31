using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Enumeration;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Unique;
using Moltaro.Lattice.Engine.Writes;
using static Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.NumberedNodes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads;

// A read by the full key of a unique index is held to what a read by primary key is, and not to what a search is: no read
// limit ends it, a close and a fault do.
public sealed class OwnerReadConditionsTests
{
    public static TheoryData<string> Forms => [.. OwnerRead.Forms];

    // The clock of the read limits moves on by an hour with each look at it.
    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Time_limit_that_a_search_by_the_same_key_exceeds_does_not_end_the_read(string form)
    {
        var clock = new ScriptedClock { Step = TimeSpan.FromHours(1) };
        await using var database = await OpenAsync(TimeSpan.FromSeconds(1), memory: null, new EngineTestInputs { ReadTimestamps = clock.Source });
        await database.Set<UniqueSchema.Numbered>().InsertAsync(Of(1, 10));

        ExpectLimit(LatticeLimitEnum.ReadTime, () => database.Set<UniqueSchema.Numbered>().Index("ByNumber").Find(IndexKey.Equal(10L), new LatticeFindOptions()));

        Assert.Equal(1, OwnerRead.Of(database, form, 10));
        Assert.Null(OwnerRead.Of(database, form, 11));
    }

    // The step of a search that returns this owner does not see the end of its entries, so what the search holds is counted.
    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Memory_limit_that_a_search_by_the_same_key_exceeds_does_not_end_the_read(string form)
    {
        await using var database = await OpenAsync(time: null, memory: 1, new EngineTestInputs());
        var value = await ValueAtTheEndOfALeaf.MakeAsync(database, "Numbered");

        ExpectLimit(LatticeLimitEnum.ReadMemory, () => database.Set<UniqueSchema.Numbered>().Index("ByNumber").Find(IndexKey.Equal(value), new LatticeFindOptions()));

        Assert.Equal(1, OwnerRead.Of(database, form, value));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Read_after_the_close_is_ObjectDisposedException_also_when_the_instance_faulted_before(string form)
    {
        await using var closed = await EngineMaster.OpenAsync(UniqueSchema.Schema);
        await closed.Set<UniqueSchema.Numbered>().InsertAsync(Of(1, 10));
        await using var faulted = await EngineMaster.OpenAsync(UniqueSchema.Schema);
        await FaultAsync(faulted);

        foreach (var database in new[] { closed, faulted })
        {
            await database.CloseAsync().AsTask().WaitAsync(Bound);

            Assert.Throws<ObjectDisposedException>(() => OwnerRead.Of(database, form, 10));
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Read_on_an_instance_that_faulted_is_Unavailable(string form)
    {
        await using var database = await EngineMaster.OpenAsync(UniqueSchema.Schema);
        await database.Set<UniqueSchema.Numbered>().InsertAsync(Of(1, 10));
        await FaultAsync(database);

        var refused = Assert.Throws<LatticeException>(() => OwnerRead.Of(database, form, 10));

        Assert.Equal(LatticeErrorEnum.Unavailable, refused.Error);
    }

    private static async Task<EngineDatabase> OpenAsync(TimeSpan? time, long? memory, EngineTestInputs inputs)
    {
        var database = EngineDatabase.Create(
            new LatticeDatabaseOptions
            {
                DatabaseName = TestOptions.DatabaseName,
                PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
                Schema = UniqueSchema.Schema,
                ReadTimeLimit = time,
                ReadMemoryLimit = memory,
            },
            inputs);
        await database.OpenAsync();

        return database;
    }

    private static async Task FaultAsync(EngineDatabase database)
    {
        database.ArmFault(EngineFaultPointEnum.BeforePublication);
        await Assert.ThrowsAsync<LatticeException>(() => database.Set<UniqueSchema.Numbered>().InsertAsync(Of(9, 90)).AsTask().WaitAsync(Bound));
        Assert.Equal(LatticeDatabaseStateEnum.Faulted, database.State);
    }

    private static void ExpectLimit(LatticeLimitEnum limit, Action search)
    {
        var refused = Assert.Throws<LatticeException>(search);

        Assert.Equal((LatticeErrorEnum.ReadLimitExceeded, limit), (refused.Error, refused.Limit));
    }
}
