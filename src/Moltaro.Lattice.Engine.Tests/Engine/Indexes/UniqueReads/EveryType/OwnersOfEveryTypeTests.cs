using System.Globalization;
using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets.Breaker;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Schema;
using Moltaro.Lattice.TestSupport.Lanes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.UniqueReads.EveryType;

// Random writes and reads by the full keys of unique indexes over every type an index holds, of one field and of up to
// twenty-eight, held against a plain list of the entities: on a master, on its child and on a master that recovered.
// LATTICE_OWNER_SEEDS and LATTICE_OWNER_FIRST_SEED size a long run.
public sealed class OwnersOfEveryTypeTests(ITestOutputHelper output)
{
    private const int Writes = 120;

    private static readonly int Seeds = LongRun.Number("LATTICE_OWNER_SEEDS", 2);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_OWNER_FIRST_SEED", 1);

    [Theory]
    [InlineData("Int64", false)]
    [InlineData("Int64", true)]
    [InlineData("String", false)]
    [InlineData("String", true)]
    [InlineData("Guid", false)]
    [InlineData("Guid", true)]
    public Task Master_and_child_read_by_every_type_of_unique_value_what_the_model_has(string keyType, bool isWide) => keyType switch
    {
        "Int64" => FollowAsync(keyType, isWide, number => (long)number),
        "String" => FollowAsync(keyType, isWide, number => number.ToString(CultureInfo.InvariantCulture)),
        _ => FollowAsync(keyType, isWide, number => new Guid(number, 0, 0, new byte[8])),
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Recovered_master_reads_by_every_type_of_unique_value_what_the_last_write_left(bool fromTheJournal, bool isWide)
    {
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            var model = new OwnerModel<long>(seed, isWide, "Int64", number => number);
            var provider = new ControlledProvider();

            await using (var master = await OpenAsync(model.Schema))
            {
                await WriteAsync(master, model, Writes);
                Read(master, "durable master", model, 20);
            }

            await using var recovered = await OpenAsync(null);
            Read(recovered, "recovered master", model, 200);
            await WriteAsync(recovered, model, Writes / 4);
            Read(recovered, "recovered master after writes", model, 100);
            Tell(model);

            async Task<EngineDatabase> OpenAsync(LatticeSchema? schema)
            {
                if (fromTheJournal)
                {
                    return await provider.OpenJournalOnlyAsync(schema);
                }

                var opened = EngineDatabase.Create(provider.Options(schema), new EngineTestInputs());
                await opened.OpenAsync().AsTask().WaitAsync(Bound);

                return opened;
            }
        }
    }

    // The most text fields an index can have. The entities have the same text in all of them but one or two.
    [Fact]
    public async Task Unique_key_of_the_most_fields_finds_its_entity_and_no_other()
    {
        const int Width = 251;
        var numbers = Enumerable.Range(1, Width).ToArray();
        var schema = LatticeSchema.Compile($$"""
            {
              "EntityTypes": [
                {
                  "Id": 1, "Name": "Widest",
                  "Fields": [
                    { "Id": 300, "Name": "Id", "Type": "Int64" },
                    {{string.Join(", ", numbers.Select(number => $$"""{ "Id": {{number}}, "Name": "F{{number}}", "Type": "String"{{(number % 2 == 0 ? ", \"Comparison\": \"OrdinalIgnoreCase\"" : "")}} }"""))}}
                  ],
                  "PrimaryKey": [300],
                  "Indexes": [ { "Id": 1, "Name": "ByAll", "Fields": [{{string.Join(", ", numbers)}}], "Unique": true } ]
                }
              ]
            }
            """);
        await using var master = await ReplicationNodes.OpenMasterAsync(schema);
        await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);
        var set = master.Set("Widest");

        foreach (var place in numbers)
        {
            var record = new LatticeRecord(set.EntityType) { ["Id"] = (long)place };

            foreach (var number in numbers)
            {
                record[$"F{number}"] = TextOf(number, place);
            }

            await set.InsertAsync(record);
        }

        await child.WaitForPositionAsync(master.Position, Bound);

        foreach (var node in new[] { master, child })
        {
            var byAll = node.Set("Widest").Index("ByAll");

            foreach (var place in numbers.Append(0))
            {
                var key = IndexKey.Equal(TextOf(1, place), TextOf(2, place), TextOf(3, place));

                foreach (var number in numbers.Skip(3))
                {
                    key = key.ThenEqual(number % 2 == 0 ? TextOf(number, place).ToUpperInvariant() : TextOf(number, place));
                }

                var found = byAll.TryView(key, static (LatticeRecordView view) => view["Id"].Get<long>(), out var id);
                Assert.True((found, id) == (place != 0, place), $"Place {place}: found {found}, entity {id}.");
                Assert.Equal(place == 0 ? null : (long)place, byAll.Get(key)?.Get<long>("Id"));
            }
        }

        static string TextOf(int number, int place) => number == place ? "other" : "same";
    }

    private async Task FollowAsync<TKey>(string keyType, bool isWide, Func<int, TKey> keyOf)
        where TKey : notnull
    {
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            var model = new OwnerModel<TKey>(seed, isWide, keyType, keyOf);
            await using var master = await ReplicationNodes.OpenMasterAsync(model.Schema);
            await WriteAsync(master, model, Writes);

            // Half of what the child has comes from its load and the rest from changes.
            await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

            for (var round = 0; round < 12; round++)
            {
                await child.WaitForPositionAsync(master.Position, Bound);
                Read(child, $"child in round {round}", model, 20);
                await WriteAsync(master, model, Writes / 12);
            }

            await child.WaitForPositionAsync(master.Position, Bound);
            Read(child, "child at the end", model, 100);
            Tell(model);
        }
    }

    private void Tell<TKey>(OwnerModel<TKey> model)
        where TKey : notnull =>
        output.WriteLine($"Seed {model.Seed}, {model.Encoding}, {model.Rows.Count} entities; found, absent and refused: "
            + string.Join(", ", model.Tally.OrderBy(index => index.Key, StringComparer.Ordinal).Select(index => $"{index.Key} {index.Value.Found}/{index.Value.Absent}/{index.Value.Refused}")));

    // After each write a few reads, on the node that writes.
    private static async Task WriteAsync<TKey>(EngineDatabase master, OwnerModel<TKey> model, int writes)
        where TKey : notnull
    {
        for (var write = 0; write < writes; write++)
        {
            var members = model.NextWrite();

            if (members.Count == 0)
            {
                continue;
            }

            using var batch = master.CreateWriteBatch();

            foreach (var (id, row, isNew) in members)
            {
                if (row is null)
                {
                    batch.Delete<EveryEntity<TKey>, TKey>(id);
                }
                else if (isNew)
                {
                    batch.Insert(row.ToEntity<TKey>());
                }
                else
                {
                    batch.Replace(row.ToEntity<TKey>());
                }
            }

            await batch.CommitAsync();
            Read(master, "master", model, 3);
        }
    }

    private static void Read<TKey>(EngineDatabase node, string name, OwnerModel<TKey> model, int reads)
        where TKey : notnull
    {
        for (var read = 0; read < reads && model.Rows.Count > 0; read++)
        {
            var (index, values) = model.NextKey();
            OwnerAnswer.Expect(node, name, model, index, values);
        }
    }
}
