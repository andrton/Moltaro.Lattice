using Moltaro.Lattice.Access;
using Moltaro.Lattice.Engine.Tests.Engine.Replication.Reloading;
using Moltaro.Lattice.TestSupport.Indexes.CollectionMembers;
using static Moltaro.Lattice.TestSupport.Concurrency.TestWait;

namespace Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.Nodes;

// A child that lost too much loads again and builds its indexes over members anew, while its master goes on writing: then it
// finds by every tag what its master does, and a search begun before the load goes no further.
public sealed class MembersAfterAReloadTests
{
    private const int Entities = 40;

    // Some are longer than an entry holds itself, so an index of the load that has ended refers to memory that has gone.
    private static readonly string[] Tags = ["hex", "Steel", "zinc", "M4", new('l', 100), new string('l', 100) + "x", new('w', 300)];

    [Fact(Skip = SkipReason.MemberIndexes)]
    public async Task Child_that_loads_again_finds_by_every_member_what_its_master_does()
    {
        var random = new Random(1);
        var stored = new Dictionary<long, string[]>();
        await using var nodes = await ReloadingNodes.OpenAsync(new ReloadSetup
        {
            Schema = ReloadSchema.With("""
                {
                  "Id": 3, "Name": "Tagged",
                  "Fields": [
                    { "Id": 1, "Name": "Id", "Type": "Int64" },
                    { "Id": 2, "Name": "Tags", "Type": "Set", "Element": { "Type": "String", "Comparison": "OrdinalIgnoreCase" } },
                    { "Id": 3, "Name": "Places", "Type": "Map", "Key": { "Type": "String" }, "Value": { "Type": "Int32" } }
                  ],
                  "PrimaryKey": [1],
                  "Indexes": [{ "Id": 1, "Name": "ByTag", "Fields": [[2, "Element"]] }, { "Id": 2, "Name": "ByPlace", "Fields": [[3, "Key"], [3, "Value"]] }]
                }
                """),
            DuringEachReload = ChangeAsync,
        });

        for (var id = 1L; id <= Entities; id++)
        {
            await WriteAsync(nodes.Master, id);
        }

        await nodes.Child.WaitForPositionAsync(nodes.Master.Position, Bound);
        ExpectFound("the first load");

        using var begun = nodes.Child.Set("Tagged").Index("ByTag").Find(IndexKey.All).GetEnumerator();
        Assert.True(begun.MoveNext());

        await nodes.LoseTooMuchAsync();
        await nodes.ReloadedAsync();
        ExpectFound("the reload");
        Assert.Equal(LatticeErrorEnum.Unavailable, Assert.Throws<LatticeException>(() => begun.MoveNext()).Error);

        await ChangeAsync(nodes.Master);
        await nodes.Child.WaitForPositionAsync(nodes.Master.Position, Bound);
        ExpectFound("writes after the reload");

        async Task ChangeAsync(EngineDatabase master)
        {
            for (var change = 0; change < Entities / 2; change++)
            {
                var id = random.Next(1, Entities + 1);

                if (change % 5 == 4 && stored.Remove(id))
                {
                    await master.Set("Tagged").DeleteAsync((long)id);
                }
                else
                {
                    await WriteAsync(master, id);
                }
            }
        }

        async Task WriteAsync(EngineDatabase master, long id)
        {
            var tagged = master.Set("Tagged");
            stored[id] = [.. Tags.Where(_ => random.Next(3) == 0)];

            await tagged.UpsertAsync(new LatticeRecord(tagged.EntityType)
            {
                ["Id"] = id,
                ["Tags"] = stored[id].ToHashSet(),
                ["Places"] = stored[id].ToDictionary(tag => tag, tag => tag.Length),
            });
        }

        void ExpectFound(string after)
        {
            foreach (var (node, name) in new[] { (nodes.Master, "master"), (nodes.Child, "child") })
            {
                var byTag = node.Set("Tagged").Index("ByTag");
                var byPlace = node.Set("Tagged").Index("ByPlace");

                foreach (var tag in Tags)
                {
                    var holders = Of(tags => tags.Contains(tag));

                    Expect($"{name} by the tag {tag}", holders, byTag.Find(IndexKey.Equal(tag.ToUpperInvariant())));
                    Expect($"{name} by the place {tag}", holders, byPlace.Find(IndexKey.Equal(tag, tag.Length)));
                    Expect($"{name} by the tag {tag} and another", Of(tags => tags.Contains(tag) && tags.Contains("hex")),
                        byTag.Find(IndexKey.Equal(tag), byTag.Condition(IndexKey.Equal("HEX"))));
                }

                Expect($"{name} by any tag", Of(tags => tags.Length > 0), byTag.Find(IndexKey.All));
            }

            long[] Of(Func<string[], bool> holds) => [.. stored.Where(entity => holds(entity.Value)).Select(entity => entity.Key).Order()];

            void Expect(string search, long[] ids, IEnumerable<LatticeRecord> found) =>
                Assert.True(ids.SequenceEqual(found.Select(tagged => tagged.Get<long>("Id")).Order()), $"The {search} did not find {string.Join(", ", ids)} after {after}.");
        }
    }
}
