using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Ownership;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using Moltaro.Lattice.TestSupport.Lanes;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Entries.Probes;

// Shelves whose members are a few values in several spellings, null among them, so that nearly every write removes, returns,
// respells or moves one of several equal members. After each write the indexes hold what ShelfIndex says, so the probe is as
// right as that is, and every spelling finds the shelves that have the value in any.
// LATTICE_PROBE_SEEDS, LATTICE_PROBE_FIRST_SEED and LATTICE_PROBE_STEPS give a long run.
public sealed class EqualSpellingsProbes
{
    private const int Shelves = 3;

    private static readonly int Seeds = LongRun.Number("LATTICE_PROBE_SEEDS", 1);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_PROBE_FIRST_SEED", 1);

    private static readonly int Steps = LongRun.Number("LATTICE_PROBE_STEPS", 150);

    [Theory]
    [InlineData("Folded", "Utf8")]
    [InlineData("Folded", "Utf16")]
    [InlineData("Region", "Utf8")]
    [InlineData("Region", "Utf16")]
    [InlineData("Depot", "Utf8")]
    [InlineData("Depot", "Utf16")]
    [InlineData("Exact", "Utf8")]
    [InlineData("Decimal", "Utf8")]
    [InlineData("Float64", "Utf8")]
    [InlineData("DateTimeOffset", "Utf8")]
    public async Task Entries_and_searches_follow_equal_members_that_go_come_back_and_change_their_spelling_or_place_by_any_write(string type, string encoding)
    {
        foreach (var seed in Enumerable.Range(FirstSeed, Seeds))
        {
            await RunAsync(type, encoding, seed);
        }
    }

    private static async Task RunAsync(string type, string encoding, int seed)
    {
        var random = new Random(seed);
        var access = ShelfAccess.Of(type);
        var groups = Spellings.Of(type);
        var change = new SpelledChange(random, access, groups);
        var provider = new ControlledProvider();
        var shelves = new SortedDictionary<long, ShelfRow>();

        await using (var master = await provider.OpenJournalOnlyAsync(access.Compile(encoding)))
        {
            for (var id = 1L; id <= Shelves; id++)
            {
                shelves[id] = new ShelfRow(id) { Elements = [] };
                await access.InsertAsync(master, shelves[id]);
            }

            for (var step = 1; step <= Steps; step++)
            {
                var before = string.Join(Environment.NewLine, shelves.Values);
                var write = await WriteAsync(master);
                Expect(master, $"{type}, {encoding}, seed {seed}, step {step}, {write}, before it{Environment.NewLine}{before}{Environment.NewLine}");

                if (step % 15 == 0)
                {
                    master.DrainRetired();

                    for (var turn = 0; turn < 64; turn++)
                    {
                        MaintenanceStep.RunTurn(master);
                    }

                    Expect(master, $"{type}, {encoding}, seed {seed}, step {step}, after maintenance");
                    OwnershipAudit.Expect(master);
                }
            }
        }

        await using var reopened = await provider.OpenJournalOnlyAsync(null);
        Expect(reopened, $"{type}, {encoding}, seed {seed}, opened again");

        foreach (var id in shelves.Keys.ToList())
        {
            await reopened.Set("Shelf").DeleteAsync(id);
            shelves.Remove(id);
            Expect(reopened, $"{type}, {encoding}, seed {seed}, {id} deleted after the open");
        }

        OwnershipAudit.Expect(reopened);

        async Task<string> WriteAsync(EngineDatabase master)
        {
            var set = master.Set("Shelf");
            var id = random.NextInt64(1, Shelves + 1);

            switch (random.Next(6))
            {
                case 0:
                    shelves[id] = change.Next(master, shelves[id], null);
                    await access.ReplaceAsync(master, shelves[id]);

                    return $"a replace of {id}";

                case 1:
                    shelves[id] = change.Next(master, shelves[id], null);
                    await set.UpsertAsync(access.ToRecord(master.Schema, shelves[id]));

                    return $"an upsert of {id}";

                case 2 or 3:
                    var update = set.CreateUpdate(id);
                    shelves[id] = change.Next(master, shelves[id], update);
                    await update.CommitAsync();

                    return $"an update of {id} by {update.Count} commands";

                case 4:
                    var batch = master.CreateWriteBatch();

                    foreach (var member in shelves.Keys.ToList())
                    {
                        var command = member == id ? null : set.CreateUpdate(member);
                        shelves[member] = change.Next(master, shelves[member], command);

                        if (command is null)
                        {
                            batch.Replace(access.ToRecord(master.Schema, shelves[member]));
                        }
                        else
                        {
                            batch.Update(command);
                        }
                    }

                    await batch.CommitAsync();

                    return $"a batch that replaces {id} and updates the others";

                default:
                    var deleted = shelves[id];
                    await set.DeleteAsync(id);
                    shelves.Remove(id);
                    Expect(master, $"{type}, {encoding}, seed {seed}, {id} deleted");
                    shelves[id] = change.Next(master, deleted, null);
                    await access.InsertAsync(master, shelves[id]);

                    return $"a delete and an insert of {id}";
            }
        }

        void Expect(EngineDatabase node, string where)
        {
            MemberEntries.Expect(node, where, access.Indexes, shelves.Values);

            foreach (var value in groups.SelectMany(group => group).Append(null))
            {
                ExpectFound("ByElement", shelf => shelf.Elements!);
                ExpectFound("ByMember", shelf => shelf.Members);
                ExpectFound("ByValue", shelf => shelf.Values.Select(entry => entry.Value));
                ExpectFound("ByLineAndNote", shelf => shelf.Lines.Select(line => line!.Value));
                ExpectFound("ByBox", shelf => (shelf.Box ?? []).Select(entry => entry.Line.Value));

                if (value is not null)
                {
                    ExpectFound("ByKeyed", shelf => shelf.Keyed.Select(entry => (object?)entry.Key));
                }

                void ExpectFound(string index, Func<ShelfRow, IEnumerable<object?>> membersOf)
                {
                    var expected = Holders(membersOf);
                    var (found, _) = ShelfAccess.FindByName(node, null, (index, IndexKey.Equal(value)), []);
                    Assert.True(expected.SequenceEqual(found.Order()), $"{where}: {index} by {value ?? "null"} found [{string.Join(", ", found)}], not [{string.Join(", ", expected)}].");

                    var both = expected.Intersect(Holders(shelf => shelf.Elements!)).ToList();
                    (found, _) = ShelfAccess.FindByName(node, new LatticeFindOptions { Reverse = true }, (index, IndexKey.Equal(value)), [("ByElement", IndexKey.Equal(value))]);
                    Assert.True(both.SequenceEqual(found.Order()), $"{where}: {index} and ByElement by {value ?? "null"} found [{string.Join(", ", found)}], not [{string.Join(", ", both)}].");
                }

                List<long> Holders(Func<ShelfRow, IEnumerable<object?>> membersOf) =>
                    [.. shelves.Values.Where(shelf => membersOf(shelf).Any(member => change.Same(member, value))).Select(shelf => shelf.Id)];
            }
        }
    }
}
