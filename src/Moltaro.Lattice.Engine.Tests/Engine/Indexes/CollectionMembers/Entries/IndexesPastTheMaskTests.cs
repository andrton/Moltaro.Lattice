using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries;

// A prepared write remembers what it does to each of the first 63 indexes of its entity type by a bit of its own, and to all
// later ones by one bit together. An index over members is kept at every place of seventy, and so are the plain indexes
// beside it, whichever of them a write changes.
public sealed class IndexesPastTheMaskTests
{
    private const int Indexes = 70;

    [Theory(Skip = SkipReason.MemberIndexes)]
    [InlineData(0)]
    [InlineData(62)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(69)]
    public async Task Index_over_members_and_the_plain_ones_around_it_are_each_kept_at_any_place_of_seventy(int place)
    {
        await using var database = await EngineMaster.OpenAsync(SchemaOf(place));
        var wide = database.Set("Wide");
        var states = new Dictionary<long, State> { [1] = new(NumbersOf(1), [1, 2]), [2] = new(NumbersOf(2), [2, 3]) };

        foreach (var (id, state) in states)
        {
            await wide.InsertAsync(RecordOf(wide, id, state));
        }

        ExpectEntries("the inserts");

        // The members alone.
        await ReplaceAsync(states[1] with { Tags = [2, 4] }, "another member");

        // One plain index alone, on either side of the shared bit, with the same members and with others.
        foreach (var number in new[] { 5, 61, 64, 68 })
        {
            await ReplaceAsync(WithAnother(states[1], number), $"another number {number}");
            await ReplaceAsync(WithAnother(states[1], number) with { Tags = [number, 2] }, $"another number {number} and another member");
        }

        await ReplaceAsync(states[1], "a replace by the same");

        var update = wide.CreateUpdate(2L);
        update.ListRemove("Tags", 0);
        await update.CommitAsync();
        states[2] = states[2] with { Tags = [3] };
        ExpectEntries("a partial update of the members");

        update = wide.CreateUpdate(2L);
        update.Assign("Number67", 1_000_000L);
        await update.CommitAsync();
        states[2].Numbers[67] = 1_000_000;
        ExpectEntries("a partial update of a number");

        await wide.DeleteAsync(1L);
        states.Remove(1);
        ExpectEntries("a delete");

        async Task ReplaceAsync(State state, string what)
        {
            await wide.ReplaceAsync(RecordOf(wide, 1, state));
            states[1] = state;
            ExpectEntries(what);
        }

        void ExpectEntries(string after)
        {
            Expect("ByTag", states.SelectMany(state => state.Value.Tags.Distinct().Select(tag => (tag, state.Key))));

            for (var number = 0; number < Indexes - 1; number++)
            {
                Expect($"ByNumber{number}", states.Select(state => (state.Value.Numbers[number], state.Key)));
            }

            void Expect(string index, IEnumerable<(long Key, long Id)> expected)
            {
                var entries = IndexContents.Of(database, "Wide", index).Entries.Select(entry => ((long)entry.Key[0]!, entry.Entity)).Order();

                Assert.True(expected.Order().SequenceEqual(entries), $"{index} holds {string.Join(", ", entries)} after {after}.");
            }
        }
    }

    private static State WithAnother(State state, int number)
    {
        var numbers = state.Numbers.ToArray();
        numbers[number] += 1_000;

        return state with { Numbers = numbers };
    }

    private static long[] NumbersOf(long id) => [.. Enumerable.Range(0, Indexes - 1).Select(number => (id * 100_000) + number)];

    private static LatticeRecord RecordOf(ILatticeSet wide, long id, State state)
    {
        var record = new LatticeRecord(wide.EntityType) { ["Id"] = id, ["Tags"] = state.Tags.ToList() };

        foreach (var (place, number) in state.Numbers.Index())
        {
            record[string.Create(CultureInfo.InvariantCulture, $"Number{place}")] = number;
        }

        return record;
    }

    // The index over the tags at the place given of seventy, and the others each over a number of its own.
    private static LatticeSchema SchemaOf(int place)
    {
        var numbers = Enumerable.Range(0, Indexes - 1).ToList();
        var indexes = numbers.Select(number => $$"""{ "Id": {{number + 2}}, "Name": "ByNumber{{number}}", "Fields": [{{number + 3}}] }""").ToList();
        indexes.Insert(place, """{ "Id": 1, "Name": "ByTag", "Fields": [[2, "Element"]] }""");

        return LatticeSchema.Compile($$"""
            {
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Wide",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int64" },
                    { "Id": 2, "Name": "Tags", "Type": "List", "Element": { "Type": "Int64" } },
                    {{string.Join(", ", numbers.Select(number => $$"""{ "Id": {{number + 3}}, "Name": "Number{{number}}", "Type": "Int64" }"""))}}
                  ],
                  "PrimaryKey": [1],
                  "Indexes": [ {{string.Join(", ", indexes)}} ]
                }
              ]
            }
            """);
    }

    private sealed record State(long[] Numbers, long[] Tags);
}
