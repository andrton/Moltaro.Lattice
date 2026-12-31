using Moltaro.Lattice.Tests.Indexes.Model.Scalars;
using Moltaro.Lattice.TestSupport.Indexes;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Tests.Indexes.ValueSets;

// Random searches by sets, by keys as wide as their index and with conditions on several indexes, over every stored type, give
// what a plain filter over the known entities gives, once each, in the order of the index or its reverse, page by page.
// LATTICE_SET_SEEDS gives the count of seeds of a long run and LATTICE_SET_FIRST_SEED the first of them; a failure names its
// seed.
public sealed class SetsAgainstAFilterTests(ITestOutputHelper output)
{
    private const int Rows = 160;

    private const int Searches = 120;

    private static readonly int Seeds = LongRun.Number("LATTICE_SET_SEEDS", 3);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_SET_FIRST_SEED", 1);

    [Fact]
    public Task Sets_and_wide_keys_over_every_type_find_what_a_filter_over_the_entities_finds() =>
        RunAsync(withConditions: false, "had matches of several values of their set");

    [Fact]
    public Task Conditions_on_one_to_three_indexes_over_every_type_find_what_a_filter_over_the_entities_finds() =>
        RunAsync(withConditions: true, "had matches of which a condition rejected some and kept others");

    private async Task RunAsync(bool withConditions, string told)
    {
        var telling = 0;

        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            telling += (seed % 3) switch
            {
                0 => await RunAsync(new EveryData<string>(seed, Rows, "String", number => $"key {number}"), withConditions),
                1 => await RunAsync(new EveryData<long>(seed, Rows, "Int64", number => number - 20), withConditions),
                _ => await RunAsync(new EveryData<Guid>(seed, Rows, "Guid", number => new Guid(number, 0, 0, new byte[8])), withConditions),
            };
        }

        output.WriteLine($"{telling} of {Seeds * Searches} searches {told}.");
        Assert.True(telling >= Seeds * Searches / 20, $"Only {telling} of {Seeds * Searches} searches {told}.");
    }

    // Half of the searches come after changes, which leave the index another shape than the inserts did. How many of them met
    // what they are made for.
    private static async Task<int> RunAsync<TKey>(EveryData<TKey> data, bool withConditions)
        where TKey : notnull
    {
        await using var database = await TestDatabases.OpenMasterAsync(data.Schema);
        var set = database.Set<EveryEntity<TKey>>();
        var telling = 0;

        foreach (var row in data.Rows)
        {
            await set.InsertAsync(row.ToEntity<TKey>());
        }

        for (var search = 0; search < Searches; search++)
        {
            if (search == Searches / 2)
            {
                await ChangeAsync(set, data);
            }

            var tells = withConditions
                ? ExpectWithConditions(database, data)
                : EveryAnswer.Expect<TKey>(database, data.On("master"), data.Rows, data.NextSearch(), data.Random) > 1;

            telling += tells ? 1 : 0;
        }

        return telling;
    }

    // Whether the search has matches that its conditions reject and others that they do not.
    private static bool ExpectWithConditions<TKey>(ILatticeDatabase database, EveryData<TKey> data)
        where TKey : notnull
    {
        var (search, conditions) = data.NextWithConditions();
        var kept = data.Rows.Where(search.Matches).ToLookup(row => conditions.All(condition => condition.Matches(row)));

        EveryAnswer.Expect<TKey>(database, data.On("master"), data.Rows, search, data.Random, conditions);

        return kept[true].Any() && kept[false].Any();
    }

    private static async Task ChangeAsync<TKey>(ILatticeSet<EveryEntity<TKey>> set, EveryData<TKey> data)
        where TKey : notnull
    {
        for (var change = 0; change < Rows; change++)
        {
            if (change % 8 == 7)
            {
                await set.DeleteAsync((TKey)data.Remove().Id);
            }
            else if (data.Change() is { } changed)
            {
                await set.ReplaceAsync(changed.ToEntity<TKey>());
            }
        }
    }

    // More entities of a value than a step walks in one round, and far more values than have any. The field is never null, so
    // that the engine compares its entries as one number each.
    [Fact]
    public async Task Values_of_many_entities_among_thousands_without_one_keep_their_borders()
    {
        const int many = 600;
        var schema = ScalarSchema.Of(new ScalarCell(ScalarTypes.Int64, Nullable: false), typeof(Sample<long>));
        await using var database = await TestDatabases.OpenMasterAsync(schema);
        var samples = database.Set<Sample<long>>();
        long[] numbers = [.. Enumerable.Repeat(-7L, many), 0L, .. Enumerable.Repeat(9L, many), .. Enumerable.Repeat(4L, 50)];
        new Random(1).Shuffle(numbers);

        foreach (var (place, number) in numbers.Index())
        {
            await samples.InsertAsync(new Sample<long> { Id = place, Value = number });
        }

        // The number 4 lies between two of the set and is not in it.
        long[] values = [9, 0, -7, long.MaxValue, long.MinValue, .. Enumerable.Range(100, 3_000).Select(value => (long)value), 9, -7];
        var key = IndexKey.In<long>(values);
        var byNumber = samples.Index("ByValue");
        List<long> forward = [.. new long[] { -7, 0, 9 }.SelectMany(number => byNumber.Find(IndexKey.Equal(number)).Select(row => row.Id))];

        Assert.Equal((2 * many) + 1, forward.Distinct().Count());
        Assert.Equal(forward, byNumber.Find(key).Select(row => row.Id));

        foreach (var reverse in new[] { false, true })
        {
            List<long> all = [.. reverse ? Enumerable.Reverse(forward) : forward];

            foreach (var offset in new[] { 0, 255, 256, 257, many - 1, many, many + 1, many + 2, (2 * many) - 1, 2 * many, (2 * many) + 1, 5_000 })
            {
                foreach (var limit in new int?[] { null, 1, 2, 256, many, many + 1, (2 * many) + 1 })
                {
                    var page = byNumber.Find(key, new LatticeFindOptions { Reverse = reverse, Offset = offset, Limit = limit });

                    Assert.Equal(all.Skip(offset).Take(limit ?? all.Count), page.Items.Select(row => row.Id));
                    Assert.True(page.HasMore == (limit is { } most && offset + most < all.Count), $"HasMore is {page.HasMore} at Offset {offset}, Limit {limit}, reverse {reverse}.");
                }
            }
        }
    }

    // The search by a set past the third place of a wide key writes the array of its bound key as it goes on.
    [Fact]
    public async Task One_wide_key_serves_searches_that_step_in_turn()
    {
        await using var database = await TestDatabases.OpenMasterAsync(MoverSchema.Schema);
        var movers = database.Set<Mover>();

        for (var id = 1; id <= 60; id++)
        {
            await movers.InsertAsync(new Mover { Id = id, Group = id % 5, Tag = id % 2 == 0 ? "a" : "b", Number = id % 3 });
        }

        var key = MoverSchema.Constants.ThenIn([4, 0, 2]).ThenEqual("A").ThenEqual(1L);
        var byWide = movers.Index("ByWide");
        long[] expected = [.. new[] { 0, 2, 4 }.SelectMany(group => Enumerable.Range(1, 60).Where(id => id % 5 == group && id % 2 == 0 && id % 3 == 1)).Select(id => (long)id)];
        var shared = byWide.Find(key);
        IEnumerator<Mover>[] searches = [shared.GetEnumerator(), shared.GetEnumerator(), byWide.Find(key).GetEnumerator()];
        var found = searches.Select(_ => new List<long>()).ToArray();

        Assert.Equal(6, expected.Length);

        // The second is a step behind the first and the third two.
        for (var round = 0; round < expected.Length + 3; round++)
        {
            for (var search = 0; search <= Math.Min(round, 2); search++)
            {
                if (searches[search].MoveNext())
                {
                    found[search].Add(searches[search].Current.Id);
                }
            }

            Assert.Equal(expected.Order(), byWide.Find(key, new LatticeFindOptions { Reverse = true }).Items.Select(mover => mover.Id).Order());
        }

        Assert.All(found, ids => Assert.Equal(expected.Order(), ids.Order()));
        Assert.Equal(expected.Order(), shared.Select(mover => mover.Id).Order());
    }

    [Fact]
    public async Task Empty_set_still_refuses_a_key_the_index_cannot_serve_and_a_closed_database()
    {
        await using var database = await TestDatabases.OpenMasterAsync(MoverSchema.Schema);
        var movers = database.Set<Mover>();
        var byGroupTag = movers.Index("ByGroupTag");
        var none = IndexKey.In<int?>([]);

        Assert.Empty(byGroupTag.Find(none.ThenEqual("a")));
        Assert.Throws<ArgumentException>(() => byGroupTag.Find(none.ThenEqual(1L)));
        Assert.Throws<ArgumentException>(() => byGroupTag.Find(none.ThenEqual("a").ThenEqual("a")));
        Assert.Throws<ArgumentException>(() => byGroupTag.Find(none.ThenEqual("a").Range(IndexBound.Inclusive("a"), null)));
        Assert.Throws<ArgumentException>(() => byGroupTag.Find(none.Range(IndexBound.Inclusive(1), null)));
        Assert.Throws<ArgumentException>(() => movers.Index("ByWide").Find(IndexKey.In<int>([]).ThenEqual<string?>(null)));

        var made = byGroupTag.Find(none);
        using var begun = byGroupTag.Find(none).GetEnumerator();
        await database.CloseAsync();

        Assert.Throws<ObjectDisposedException>(() => begun.MoveNext());
        Assert.Throws<ObjectDisposedException>(() => begun.MoveNext());
        Assert.Throws<ObjectDisposedException>(() => made.ToList());
        Assert.Throws<ObjectDisposedException>(() => byGroupTag.Find(none).ToList());
        Assert.Throws<ObjectDisposedException>(() => byGroupTag.Find(none, new LatticeFindOptions { Limit = 1 }));
    }
}
