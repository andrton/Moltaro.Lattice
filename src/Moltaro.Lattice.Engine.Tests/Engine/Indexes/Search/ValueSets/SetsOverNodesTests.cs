using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Persistence;
using Moltaro.Lattice.Engine.Tests.Engine.Replication;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.TestSupport.Indexes.EveryType;
using Moltaro.Lattice.TestSupport.Lanes;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.Search.ValueSets;

// Sets, wide keys and conditions over every stored type find on a child, at the position of its master, and on a master that
// recovered what a plain filter over the known entities finds; and a search never goes on over the data of another load.
// LATTICE_SET_SEEDS and LATTICE_SET_FIRST_SEED size a long run.
public sealed class SetsOverNodesTests
{
    private const int Rows = 120;

    private const int Searches = 40;

    private static readonly int Seeds = LongRun.Number("LATTICE_SET_SEEDS", 1);

    private static readonly int FirstSeed = LongRun.Number("LATTICE_SET_FIRST_SEED", 1);

    [Fact]
    public async Task Child_finds_by_sets_wide_keys_and_conditions_what_its_master_does_at_one_position_of_both()
    {
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            var data = DataOf(seed);
            await using var master = await ReplicationNodes.OpenMasterAsync(data.Schema);
            await InsertAsync(master, data);
            await using var child = await ReplicationNodes.OpenChildAsync(master.ListenUri!);

            // First what the load brought, then what changes did.
            for (var round = 0; round < 2; round++)
            {
                await child.WaitForPositionAsync(master.Position, Bound);
                Search(master, $"master in round {round}", data);
                Search(child, $"child in round {round}", data);
                await ChangeAsync(master, data);
            }

            await child.WaitForPositionAsync(master.Position, Bound);
            Search(child, "child after the last change", data);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovered_master_finds_by_sets_wide_keys_and_conditions_what_the_last_write_left(bool fromTheJournal)
    {
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            var data = DataOf(seed + 1);
            var provider = new ControlledProvider();

            await using (var master = await OpenAsync(first: true))
            {
                await InsertAsync(master, data);
                await ChangeAsync(master, data);
            }

            await using var recovered = await OpenAsync(first: false);
            Search(recovered, "recovered master", data);
            await ChangeAsync(recovered, data);
            Search(recovered, "recovered master after a change", data);

            async Task<EngineDatabase> OpenAsync(bool first)
            {
                if (fromTheJournal)
                {
                    return await provider.OpenJournalOnlyAsync(first ? data.Schema : null);
                }

                var opened = EngineDatabase.Create(provider.Options(first ? data.Schema : null), new EngineTestInputs());
                await opened.OpenAsync().AsTask().WaitAsync(Bound);

                return opened;
            }
        }
    }

    // One search has begun a value, one has begun and taken no step, one looks for nothing, and one is only made.
    [Fact]
    public async Task Search_begun_before_a_reload_is_refused_at_every_step_after_it_and_one_begun_later_finds_the_new_load()
    {
        await using var nodes = await ReloadingNodes.OpenAsync();
        var entries = nodes.Child.Set<ReloadSchema.Entry>();
        var byLogin = entries.Index("ByLogin");
        var logins = IndexKey.In([ReloadSchema.LoginOf(3), "none", ReloadSchema.LoginOf(1), ReloadSchema.LoginOf(2)]);
        var made = byLogin.Find(logins);
        IEnumerator<ReloadSchema.Entry>[] begun =
        [
            byLogin.Find(logins).GetEnumerator(), byLogin.Find(logins).GetEnumerator(), byLogin.Find(IndexKey.In<string>([])).GetEnumerator(),
            entries.Index("ByArea").Find(IndexKey.In([ReloadSchema.Area, "none"]).Range(IndexBound.Inclusive(0L), null)).GetEnumerator(),
        ];

        Assert.True(begun[0].MoveNext());
        Assert.Equal(1, begun[0].Current.Id);
        Assert.True(begun[3].MoveNext());

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();

        foreach (var steps in begun)
        {
            for (var step = 0; step < 3; step++)
            {
                Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => steps.MoveNext()).Error);
            }

            steps.Dispose();
            Assert.False(steps.MoveNext());
        }

        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Equal([(1L, nodes.Round), (2L, nodes.Round), (3L, nodes.Round)], made.Select(entry => (entry.Id, entry.Round)));
        }
    }

    // A search and a condition made before the reload take their indexes from the load the search begins in. The addresses are
    // longer than an entry holds a copy of, so an index of the load that has ended looks for them in memory that has gone.
    [Fact]
    public async Task Search_with_a_condition_begun_before_a_reload_is_refused_after_it_and_what_was_only_made_before_it_finds_the_new_load()
    {
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            Schema = ReloadSchema.With("""
                {
                  "Id": 3, "Name": "Place",
                  "Fields": [{ "Id": 1, "Name": "Id", "Type": "Int64" }, { "Id": 2, "Name": "Number", "Type": "Int64" }, { "Id": 3, "Name": "Address", "Type": "String" }],
                  "PrimaryKey": [1],
                  "Indexes": [{ "Id": 1, "Name": "ByNumber", "Fields": [2] }, { "Id": 2, "Name": "ByAddress", "Fields": [3] }]
                }
                """),
        });

        for (var id = 1L; id <= 4; id++)
        {
            var ofMaster = nodes.Master.Set("Place");
            await ofMaster.InsertAsync(new LatticeRecord(ofMaster.EntityType) { ["Id"] = id, ["Number"] = 10 - id, ["Address"] = AddressOf(id) });
        }

        await nodes.Child.WaitForPositionAsync(nodes.Master.Position, Bound);
        var places = nodes.Child.Set("Place");
        var someAddresses = places.Index("ByAddress").Condition(IndexKey.In([AddressOf(3), "none", AddressOf(1), AddressOf(4)]));
        var made = places.Index("ByNumber").Find(IndexKey.All.Range(IndexBound.Exclusive(6L), null), someAddresses);
        var madeAndNotEnumerated = places.Index("ByNumber").Find(IndexKey.All.Range(IndexBound.Exclusive(6L), null), someAddresses);
        using var begun = made.GetEnumerator();
        using var beforeItsFirstStep = made.GetEnumerator();

        Assert.True(begun.MoveNext());
        Assert.Equal(3L, begun.Current["Id"]);

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();

        foreach (var steps in new[] { begun, beforeItsFirstStep })
        {
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => steps.MoveNext()).Error);
            Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => steps.MoveNext()).Error);
        }

        Assert.Equal([3L, 1L], madeAndNotEnumerated.Select(place => place["Id"]));
        Assert.Equal([3L, 1L], made.Select(place => place["Id"]));
        Assert.Equal([1L, 3L, 4L], places.Index("ByNumber").Find(IndexKey.All, new LatticeFindOptions { Reverse = true }, someAddresses).Items.Select(place => place["Id"]));

        static string AddressOf(long id) => new string('x', 100) + id;
    }

    private static EveryData<long> DataOf(int seed) => new(seed, Rows, "Int64", number => number - 20);

    private static async Task InsertAsync(EngineDatabase master, EveryData<long> data)
    {
        foreach (var row in data.Rows)
        {
            await master.Set<EveryEntity<long>>().InsertAsync(row.ToEntity<long>());
        }
    }

    private static async Task ChangeAsync(EngineDatabase master, EveryData<long> data)
    {
        var set = master.Set<EveryEntity<long>>();

        for (var change = 0; change < Rows / 2; change++)
        {
            if (change % 6 == 5)
            {
                await set.DeleteAsync((long)data.Remove().Id);
            }
            else if (data.Change() is { } changed)
            {
                await set.ReplaceAsync(changed.ToEntity<long>());
            }
        }
    }

    private static void Search(EngineDatabase node, string name, EveryData<long> data)
    {
        for (var search = 0; search < Searches; search++)
        {
            EveryAnswer.Expect<long>(node, data.On(name), data.Rows, data.NextSearch(), data.Random);

            var (searched, conditions) = data.NextWithConditions();
            EveryAnswer.Expect<long>(node, data.On(name), data.Rows, searched, data.Random, conditions);
        }
    }
}
