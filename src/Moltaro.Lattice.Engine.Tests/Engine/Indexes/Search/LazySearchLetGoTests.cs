using System.Runtime.CompilerServices;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Entities;
using Moltaro.Lattice.Engine.Sets;
using Moltaro.Lattice.Engine.Writes;
using Moltaro.Lattice.TestSupport.Enumeration;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search;

// A lazy search lets go of what it remembers, a search by a set of its bound values too, once it is over: at its end, on
// Dispose, or at a step refused for good (docs/design/ordered-index.md, "How a range is walked" and "A set of values"). An
// application that keeps the finished search then keeps its object and the key and the conditions it was given, with the values
// of their sets, which a second enumeration needs. The test holds the search and weak references to what it remembered.
[Collection<ForcedGarbageCollectionCollection>]
public sealed class LazySearchLetGoTests
{
    private const int Rows = 50;

    // A memory limit that holds the keys of the first 12 entities and fails the search at the 13th, whose
    // room doubles the places of the keys (ReturnedKeys).
    private const long MemoryLimit = 200;

    private static readonly long[] Set = [9, 7];

    // What the values of the set count, 32 bytes each and the head of their array (LatticeDatabaseOptions.ReadMemoryLimit).
    private const long SetBytes = 24 + (2 * 32);

    public static TheoryData<string, string> Ends => new MatrixTheoryData<string, string>(
        ["walked to its end", "disposed before its end", "failed with ReadTime", "failed with ReadMemory", "failed after the close", "failed after a fault"],
        ["a value", "a set", "a value and conditions"]);

    [Theory]
    [MemberData(nameof(Ends))]
    public async Task Lazy_search_lets_go_of_what_it_remembered_once_it_is_over(string end, string by)
    {
        await using var database = await OpenWithRowsAsync(
            end == "failed with ReadTime" ? ReadTimes.Limit : null,
            end == "failed with ReadMemory" ? MemoryLimit + (by == "a value" ? 0 : SetBytes) : null);
        var byNumber = database.Set<IndexSchema.Counted>().Index("ByNumber");
        var matches = by switch
        {
            "a value" => byNumber.Find(IndexKey.Equal(7L)),
            "a set" => byNumber.Find(IndexKey.In<long>(Set)),
            _ => byNumber.Find(IndexKey.Equal(7L), byNumber.Condition(IndexKey.In<long>(Set)), byNumber.Condition(IndexKey.All)),
        };
        using var walk = matches.GetEnumerator();

        Assert.True(walk.MoveNext());
        Assert.True(walk.MoveNext());

        var remembered = RememberedBy(walk, by);

        switch (end)
        {
            case "walked to its end":
                var returned = 2;

                while (walk.MoveNext())
                {
                    returned++;
                }

                Assert.Equal(Rows, returned);
                break;
            case "disposed before its end":
                walk.Dispose();
                break;
            case "failed with ReadTime":
                // Held at a root it takes for longer than the limit, that step still returns its entity; the next one fails.
                database.ArmReadSwitch(_ => Thread.Sleep(ReadTimes.BeyondTheLimit));
                Assert.True(walk.MoveNext());
                ExpectLimit(LatticeLimitEnum.ReadTime, Record.Exception(() => walk.MoveNext()));
                break;
            case "failed after the close":
                await database.CloseAsync();
                Assert.IsType<ObjectDisposedException>(Record.Exception(() => walk.MoveNext()), exactMatch: false);
                break;
            case "failed after a fault":
                database.ArmFault(EngineFaultPointEnum.BeforePublication);
                Assert.IsType<LatticeException>(await Record.ExceptionAsync(async () =>
                    await database.Set<IndexSchema.Counted>().ReplaceAsync(new IndexSchema.Counted { Id = 1, Number = 7 })));
                Assert.Equal(LatticeErrorEnum.Unavailable, Assert.IsType<LatticeException>(Record.Exception(() => walk.MoveNext())).Error);
                break;
            default:
                ExpectLimit(LatticeLimitEnum.ReadMemory, Record.Exception(() =>
                {
                    while (walk.MoveNext())
                    {
                    }
                }));
                break;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.All(remembered, held => Assert.False(held.IsAlive, $"A lazy search {end} still holds what it remembered."));
        GC.KeepAlive(matches);
    }

    // In a frame of its own, so that nothing of the test's frame references it: what the search remembers, the values
    // of the set of its key and its conditions.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RememberedBy(IEnumerator<IndexSchema.Counted> walk, string by)
    {
        if (walk is MatchesByKeys<ClassCopy<IndexSchema.Counted>, IndexSchema.Counted> byKeys)
        {
            var (values, conditions, progress) = byKeys.Held;

            return
            [
                new WeakReference(Assert.IsType<WalkProgress>(progress)),
                new WeakReference(Assert.IsType<Array>(by == "a set" ? values : conditions, exactMatch: false)),
            ];
        }

        var search = Assert.IsType<IndexMatches<ClassCopy<IndexSchema.Counted>, IndexSchema.Counted>>(walk);

        return [new WeakReference(Assert.IsType<WalkProgress>(search.Progress))];
    }

    // A master of the engine with the entities 1 to 50 of Counted, of Number 7, under the read limits given.
    private static async Task<EngineDatabase> OpenWithRowsAsync(TimeSpan? readTimeLimit, long? readMemoryLimit)
    {
        var database = (EngineDatabase)LatticeDatabase.Create(new LatticeDatabaseOptions
        {
            DatabaseName = TestOptions.DatabaseName,
            PersistenceMode = LatticePersistenceModeEnum.MemoryOnly,
            Schema = IndexSchema.Utf8,
            ReadTimeLimit = readTimeLimit,
            ReadMemoryLimit = readMemoryLimit,
        });

        await database.OpenAsync();

        for (var id = 1L; id <= Rows; id++)
        {
            await database.Set<IndexSchema.Counted>().InsertAsync(new IndexSchema.Counted { Id = id, Number = 7 });
        }

        return database;
    }

    private static void ExpectLimit(LatticeLimitEnum limit, Exception? failure)
    {
        var exception = Assert.IsType<LatticeException>(failure);

        Assert.Equal(LatticeErrorEnum.ReadLimitExceeded, exception.Error);
        Assert.Equal(limit, exception.Limit);
    }
}
