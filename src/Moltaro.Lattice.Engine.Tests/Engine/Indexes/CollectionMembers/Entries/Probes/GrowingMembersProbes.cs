using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Budgeting;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Storage;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries.Probes;

// One collection grows from nothing through every form it is stored in and back, one member at a time across each border and
// by leaps between them, by commands and by replaces, and exchanges members in each form. After every write the indexes hold
// what ShelfIndex says, every block has its owner, and the memory charged is the memory held.
// LATTICE_PROBE_FIRST_SEED gives another seed and LATTICE_PROBE_LEAPS more leaps.
public sealed class GrowingMembersProbes(ITestOutputHelper output)
{
    private const long Limit = 256L * 1024 * 1024;

    private const int Small = 20;

    private static readonly int Seed = LongRun.Number("LATTICE_PROBE_FIRST_SEED", 1);

    private static readonly int Leaps = LongRun.Number("LATTICE_PROBE_LEAPS", 4);

    public static TheoryData<string, string> Cases =>
        new MatrixTheoryData<string, string>(["Elements", "Members", "Keyed", "Values", "Lines", "Box"], ["Int64", "Decimal", "Folded", "Depot"]);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Entries_and_owned_memory_are_exact_after_every_member_that_comes_or_goes_across_every_form_of_a_collection(string name, string type)
    {
        var random = new Random(Seed);
        var access = ShelfAccess.Of(type);
        var schema = access.Compile("Utf8");
        var borders = GrowingCollection.BordersOf(schema, name);
        var growing = new GrowingCollection(name, type, access, random);
        var neighbour = new GrowingCollection(name, type, access, random);
        neighbour.ChangeTo(Small);
        var beside = neighbour.Shelf with { Id = 2 };
        var allocator = new CountingNativeAllocator();
        var writes = 0;

        await using (var database = await InstanceBudget.OpenAsync(Limit, allocator, schema: schema))
        {
            await access.InsertAsync(database, beside);
            await access.InsertAsync(database, growing.Shelf);
            Expect(database, "the insert");

            await StepsAsync(database, Small);
            await ExchangeAsync(database);
            await StepsAsync(database, 0);
            await StepsAsync(database, Small / 2);
            await ExchangeAsync(database);

            foreach (var border in borders.Where(border => border > Small))
            {
                await LeapAsync(database, border - 2);
                await StepsAsync(database, border + 2);
                await ExchangeAsync(database);
                await StepsAsync(database, border - 2);
                await LeapAsync(database, CollectionSizeOf(random, borders[^1]));
            }

            for (var leap = 0; leap < Leaps; leap++)
            {
                await LeapAsync(database, CollectionSizeOf(random, borders[^1]));
                await StepsAsync(database, Math.Max(0, growing.Count + random.Next(-1, 2)));
            }

            await LeapAsync(database, Small);
            await StepsAsync(database, 0);
            await database.Set("Shelf").DeleteAsync(1L);
            MemberEntries.Expect(database, $"{name} of {type}, seed {Seed}, after the delete", access.Indexes, [beside]);
            await database.Set("Shelf").DeleteAsync(2L);
            ExpectMemory(database);
            output.WriteLine($"{name} of {type}, seed {Seed}: {writes} writes across the borders {string.Join(", ", borders)}.");
        }

        allocator.ExpectEverythingReturned();

        // One member at a time, every third time by a replace.
        async Task StepsAsync(EngineDatabase database, int count)
        {
            while (growing.Count != count)
            {
                var before = growing.Count;

                if (random.Next(3) == 0)
                {
                    await LeapAsync(database, before + Math.Sign(count - before));
                    continue;
                }

                var update = database.Set("Shelf").CreateUpdate(1L);

                if (count > before)
                {
                    growing.Add(schema, update);
                }
                else
                {
                    growing.Remove(schema, update);
                }

                await update.CommitAsync();
                Expect(database, $"an update from {before} to {growing.Count}");
            }
        }

        // Members change and their count does not.
        async Task ExchangeAsync(EngineDatabase database)
        {
            for (var change = 0; change < 2; change++)
            {
                growing.ExchangeOne();
                await LeapAsync(database, growing.Count);
            }
        }

        async Task LeapAsync(EngineDatabase database, int count)
        {
            var before = growing.Count;
            growing.ChangeTo(count);
            await access.ReplaceAsync(database, growing.Shelf);
            Expect(database, $"a replace from {before} to {count}");
        }

        void Expect(EngineDatabase database, string write)
        {
            writes++;
            MemberEntries.Expect(database, $"{name} of {type}, seed {Seed}, after the write {writes}, {write}", access.Indexes, [growing.Shelf, beside]);
            ExpectMemory(database);
        }

        void ExpectMemory(EngineDatabase database)
        {
            database.DrainRetired();
            OwnershipAudit.Expect(database);
            HeldInventory.ExpectAtRest(database, allocator);
        }
    }

    // As many small ones as large ones.
    private static int CollectionSizeOf(Random random, int largestBorder) => (int)Math.Pow(largestBorder * 2.2, random.NextDouble());
}
